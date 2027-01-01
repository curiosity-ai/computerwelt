#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Prepare deterministic application inputs and a same-kernel specification
for the native x86 front end.

Requires x86-perf-prepare.sh and three roots from x86-perf-image.py. Arguments:
OUTPUT PYTHON_AMD64 NODE_AMD64 KERNEL [AFTER_KERNEL]
This reconstructs workload categories, not unpublished PR #100 input files.
"""
import argparse
import hashlib
import json
from pathlib import Path
import shutil

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("out", type=Path)
p.add_argument("python", type=Path)
p.add_argument("node", type=Path)
p.add_argument("kernel", type=Path, help="common kernel, or the first of two kernels")
p.add_argument("after", nargs="?", type=Path, help="second kernel for a before/after comparison")
a = p.parse_args()
root = Path(__file__).resolve().parents[2]
assets = a.out / "assets"
bench = assets / "bench"
bench.mkdir(parents=True, exist_ok=True)
header = "# SPDX-License-Identifier: GPL-2.0-or-later\n# Copyright (C) 2026 Jeremy Su\n"
(bench / "python-loop.py").write_text(header + """s = 1
for i in range(2000000):
    s = ((s * 1664525 + i + 1013904223) ^ (s >> 7)) & 0xffffffff
print(s)
""")
(bench / "python-mix.py").write_text(header + """import decimal, hashlib, json, re, sys, zlib
data = open(sys.argv[1], 'rb').read()
h = hashlib.sha256()
for r in range(5):
    objects = [{'id':i, 'text':'item-%08x' % (i * 7919), 'value':i / 7} for i in range(10000)]
    encoded = json.dumps(objects, sort_keys=True, separators=(',', ':')).encode()
    assert json.loads(encoded) == objects
    compressed = zlib.compress(data, 6)
    assert zlib.decompress(compressed) == data
    words = re.findall(rb'item-[0-9a-f]+', encoded)
    assert len(words) == 10000
    d = sum(decimal.Decimal(i).sqrt() for i in range(1, 1001))
    h.update(encoded); h.update(compressed); h.update(str(d).encode())
print(h.hexdigest())
""")
shutil.copyfile(root / "test/guest/app/cpu.js", bench / "cpu.js")
(bench / "node-crypto.cjs").write_text("// SPDX-License-Identifier: MIT\n// Copyright (C) 2026 Jeremy Su\n" + """const c = require('node:crypto');
const fs = require('node:fs');
const data = fs.readFileSync(process.argv[2]);
const key = Buffer.alloc(32, 7), iv = Buffer.alloc(12, 3);
const privateKey = c.createPrivateKey({key:Buffer.from('302e020100300506032b657004220420' + '9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60', 'hex'), format:'der', type:'pkcs8'});
const publicKey = c.createPublicKey(privateKey);
const h = c.createHash('sha256');
for (let i = 0; i < 4; i++) {
  h.update(c.pbkdf2Sync(key, 'unkernel', 10000, 32, 'sha256'));
  for (const algorithm of ['aes-256-gcm', 'chacha20-poly1305']) {
    const cipher = c.createCipheriv(algorithm, key, iv, {authTagLength:16});
    const encrypted = Buffer.concat([cipher.update(data), cipher.final()]);
    const tag = cipher.getAuthTag();
    const decipher = c.createDecipheriv(algorithm, key, iv, {authTagLength:16});
    decipher.setAuthTag(tag);
    if (!Buffer.concat([decipher.update(encrypted), decipher.final()]).equals(data)) throw Error('round trip');
    h.update(encrypted); h.update(tag);
  }
  const signature = c.sign(null, data, privateKey);
  if (!c.verify(null, data, publicKey, signature)) throw Error('Ed25519');
  h.update(signature); h.update(c.createHash('sha512').update(data).digest());
}
console.log(h.digest('hex'));
""")
(bench / "spawn.sh").write_text(header + """i=0
while [ "$i" -lt 40 ]; do
    /usr/bin/true || exit 1
    i=$((i+1))
done
printf 'spawn40-ok\\n'
""")
# Half structured text and half deterministic pseudo-random blocks. Store
# the actual bytes and hashes; a compression ratio is not an input identity.
state = 1
with (bench / "data8m.bin").open("wb") as f:
    for block in range(2048):
        if block % 2 == 0:
            f.write((b"unkernel CPU benchmark data 0123456789 abcdef\n" * 100)[:4096])
        else:
            data = bytearray(4096)
            for i in range(4096):
                state = (state * 1664525 + 1013904223) & 0xffffffff
                data[i] = state >> 24
            f.write(data)
assert (bench / "data8m.bin").stat().st_size == 8 << 20
(bench / "data4m.bin").write_bytes((bench / "data8m.bin").read_bytes()[:4 << 20])
(bench / "numbers.txt").write_text(''.join(str((i * 48271) % 2147483647 - 1073741824) + '\n' for i in range(200000)))

spec = json.loads((root / "test/x64-tools/x86-kernel-bench.example.json").read_text())
if a.after is None:
    spec["kernels"] = [dict(name="common", file=str(a.kernel))]
else:
    spec["kernels"] = [dict(name="before", file=str(a.kernel)), dict(name="after", file=str(a.after))]
spec["inputManifest"] = str(a.out / "inputs.sha256")
spec["mounts"] = {"/mnt/assets": str(assets), "/mnt/python": str(a.python), "/mnt/node": str(a.node)}
spec["env"].update(LC_ALL="C", PYTHONHASHSEED="0")
spec["setup"] = [["sh", "-c", "cp -a /mnt/assets/lib/. /lib/ && cp -a /mnt/assets/usr/bin/. /usr/bin/ && cp -a /mnt/assets/bench /bench && "
    "mkdir -p /python /node && cp -a /mnt/python/. /python/ && cp -a /mnt/node/. /node/"]]
for dest in ["/python", "/node"]:
    spec["setup"].append(["sh", "-c", f"cp -a /mnt/assets/lib/. {dest}/lib/ && "
        f"cp -a /mnt/assets/bench {dest}/bench && cp -a /mnt/assets/usr/bin/. {dest}/usr/bin/ && "
        f"rm -f {dest}/bin/sh && ln -s /usr/bin/kw-arm-sh {dest}/bin/sh && "
        f"mkdir -p {dest}/proc {dest}/sys {dest}/dev && "
        f"mount --bind /proc {dest}/proc && mount --bind /sys {dest}/sys && mount --bind /dev {dest}/dev"])
    spec["setup"].append(["chroot", dest, "/usr/bin/kw-arm-sh", "-c",
        "test -r /proc/self/maps && test -r /sys/devices/system/cpu/possible && test -c /dev/null && /usr/bin/lscpu >/dev/null"])
spec["workloads"] = [spec["workloads"][-1]]


def workload(name, image, binary, args, host_args=None, python=False, cwd=None):
    image = image.resolve()
    libraries = str(image / "usr/lib/x86_64-linux-gnu") + ":" + str(image / "usr/local/lib")
    host = dict(file=str(image / "lib64/ld-linux-x86-64.so.2"),
                args=["--library-path", libraries, str(image / binary.lstrip("/")), *(host_args if host_args is not None else args)],
                env={"LC_ALL": "C", "PYTHONHASHSEED": "0"})
    if python:
        host["env"]["PYTHONHOME"] = str(image / "usr/local")
    if cwd:
        host["cwd"] = str(bench.resolve())
    spec["workloads"].append(dict(name=name, root="/python" if image == a.python.resolve() else "/node",
        argv=[binary, *args], host=host, timeout=120000, **({"cwd": cwd} if cwd else {})))


workload("gzip8m", a.python, "/usr/bin/gzip", ["-n", "-c", "-6", "/bench/data8m.bin"], ["-n", "-c", "-6", str((bench / "data8m.bin").resolve())])
workload("sha256sum4m", a.python, "/usr/bin/sha256sum", ["data4m.bin"], cwd="/bench")
workload("sort200k", a.python, "/usr/bin/sort", ["-n", "/bench/numbers.txt"], ["-n", str((bench / "numbers.txt").resolve())])
workload("python-loop", a.python, "/usr/local/bin/python3", ["/bench/python-loop.py"], [str((bench / "python-loop.py").resolve())], python=True)
workload("python-mix", a.python, "/usr/local/bin/python3", ["/bench/python-mix.py", "/bench/data8m.bin"], [str((bench / "python-mix.py").resolve()), str((bench / "data8m.bin").resolve())], python=True)
workload("python-start", a.python, "/usr/local/bin/python3", ["-c", "pass"], python=True)
workload("spawn40", a.python, "/usr/bin/dash", ["/bench/spawn.sh"], [str((bench / "spawn.sh").resolve())])
workload("node-cpu", a.node, "/usr/local/bin/node", ["/bench/cpu.js", "40"], [str((bench / "cpu.js").resolve()), "40"])
workload("node-crypto", a.node, "/usr/local/bin/node", ["/bench/node-crypto.cjs", "/bench/data4m.bin"], [str((bench / "node-crypto.cjs").resolve()), str((bench / "data4m.bin").resolve())])
workload("node-start", a.node, "/usr/local/bin/node", ["-e", "0"])
for w in spec["workloads"]:
    if w["name"] == "coremark3000":
        w["host"]["file"] = str(bench / "coremark-x64")
with (a.out / "inputs.sha256").open("w") as manifest:
    for f in sorted(assets.rglob("*")):
        if f.is_file() and not f.is_symlink():
            manifest.write(hashlib.sha256(f.read_bytes()).hexdigest() + "  " + str(f.relative_to(a.out)) + "\n")
spec["inputs"] = [str(f) for image in [a.python, a.node] for f in sorted(image.rglob("*")) if f.is_file() and not f.is_symlink()]
(a.out / "applications.json").write_text(json.dumps(spec, indent=2) + "\n")
print(a.out / "applications.json")
