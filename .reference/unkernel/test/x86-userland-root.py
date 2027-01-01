#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Prepare an isolated amd64 Alpine root for x86-userland.mjs (run on desktop).

Downloads and extracts packages only; never runs package installation scripts.
The manifest retains the repository, package versions and archive SHA-256s.
"""
import argparse
import hashlib
import io
import json
import os
import posixpath
from pathlib import Path
import re
import tarfile
import urllib.request

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("out", type=Path)
p.add_argument("--repo", default="https://dl-cdn.alpinelinux.org/alpine/v3.24/main/x86_64")
a = p.parse_args()
a.out.mkdir(parents=True, exist_ok=True)
cache = a.out / ".archives"
cache.mkdir(exist_ok=True)
# Keep guest-absolute symlinks relative inside this host-side staging root.
for path in a.out.rglob("*"):
    if path.is_symlink() and os.readlink(path).startswith("/"):
        target = a.out / os.readlink(path).lstrip("/")
        path.unlink()
        path.symlink_to(os.path.relpath(target, path.parent))


def fetch(name):
    path = cache / name
    if not path.exists():
        path.write_bytes(urllib.request.urlopen(a.repo + "/" + name).read())
    return path.read_bytes()


index = fetch("APKINDEX.tar.gz")
with tarfile.open(fileobj=io.BytesIO(index)) as t:
    text = t.extractfile("APKINDEX").read().decode()
packages, providers = {}, {}
for record in text.split("\n\n"):
    fields = dict(line.split(":", 1) for line in record.splitlines() if ":" in line)
    if "P" not in fields:
        continue
    name = fields["P"]
    packages[name] = fields
    for item in fields.get("p", "").split():
        providers.setdefault(item.split("=")[0], name)

done, manifest = set(), []


def install(dep):
    dep = re.split(r"[<>=~]", dep)[0]
    if dep.startswith("!"):
        return
    name = dep if dep in packages else providers[dep]
    if name in done:
        return
    done.add(name)
    fields = packages[name]
    for child in fields.get("D", "").split():
        install(child)
    archive = name + "-" + fields["V"] + ".apk"
    data = fetch(archive)
    # APK v2 has concatenated gzip/tar members; tarfile's ignore_zeros reads
    # past the signature/control archives into the data archive.
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz", ignore_zeros=True) as t:
        members = [m for m in t if not m.name.startswith(".") and not m.isdev()]
        for member in members:
            if member.issym() and member.linkname.startswith("/"):
                member.linkname = posixpath.relpath(member.linkname.lstrip("/"), posixpath.dirname(member.name) or ".")
        t.extractall(a.out, members=members, filter="tar")
    manifest.append(dict(name=name, version=fields["V"], archive=archive,
                         sha256=hashlib.sha256(data).hexdigest()))


for dep in ["busybox", "musl", "openssh-server", "openssh-client-default", "python3"]:
    install(dep)
for path in ["etc/ssh", "root/.ssh", "run/sshd", "dev", "proc", "tmp", "bin"]:
    (a.out / path).mkdir(parents=True, exist_ok=True)
for name in ["sh", "true", "id"]:
    dest = a.out / "bin" / name
    if not dest.exists() and not dest.is_symlink():
        dest.symlink_to("busybox")
(a.out / "etc/passwd").write_text("root:x:0:0:root:/root:/bin/sh\nsshd:x:74:74:sshd:/var/empty:/bin/false\n")
(a.out / "etc/group").write_text("root:x:0:\nsshd:x:74:\n")
(a.out / "etc/shadow").write_text("root::19000:0:99999:7:::\n")
(a.out / "manifest.json").write_text(json.dumps(dict(repository=a.repo,
    index_sha256=hashlib.sha256(index).hexdigest(), packages=manifest), indent=2) + "\n")
print(f"Prepared {len(done)} packages in {a.out}")
