#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-2.0-or-later
# Copyright (C) 2026 Jeremy Su
"""Extract an official Docker Hub image into a disposable benchmark root.

No daemon, chroot, installation scripts or emulator is used. Layers are
verified by digest; absolute guest symlinks become equivalent relative links.
An existing nonempty destination is never overwritten.
"""
import argparse
import hashlib
import json
from pathlib import Path
import posixpath
import shutil
import tarfile
import urllib.parse
import urllib.request

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("image", help="official image:tag or image@sha256:digest")
p.add_argument("out", type=Path)
p.add_argument("--arch", choices=["amd64", "arm64"], default="amd64")
p.add_argument("--cache", type=Path, default=Path("vendor/downloads/oci"))
a = p.parse_args()
repo, reference = a.image.split("@", 1) if "@" in a.image else a.image.rsplit(":", 1)
if "/" not in repo:
    repo = "library/" + repo
if not repo.startswith("library/") or ".." in repo:
    p.error("only official Docker Hub library images are accepted")
scope = urllib.parse.urlencode(dict(service="registry.docker.io", scope="repository:" + repo + ":pull"))
token = json.load(urllib.request.urlopen("https://auth.docker.io/token?" + scope))["token"]
headers = {"Authorization": "Bearer " + token, "Accept": ", ".join([
    "application/vnd.oci.image.index.v1+json", "application/vnd.docker.distribution.manifest.list.v2+json",
    "application/vnd.oci.image.manifest.v1+json", "application/vnd.docker.distribution.manifest.v2+json"])}
base = "https://registry-1.docker.io/v2/" + repo


def digest(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def manifest(ref):
    data = urllib.request.urlopen(urllib.request.Request(base + "/manifests/" + ref, headers=headers)).read()
    if ref.startswith("sha256:") and digest(data) != ref:
        raise RuntimeError("manifest digest mismatch")
    return json.loads(data), digest(data)


index, index_digest = manifest(reference)
if "manifests" in index:
    selected = [m for m in index["manifests"] if m.get("platform", {}).get("os") == "linux"
                and m.get("platform", {}).get("architecture") == a.arch]
    if len(selected) != 1:
        raise RuntimeError("expected exactly one matching Linux platform")
    image, image_digest = manifest(selected[0]["digest"])
else:
    image, image_digest = index, index_digest
configuration = urllib.request.urlopen(urllib.request.Request(base + "/blobs/" + image["config"]["digest"], headers=headers)).read()
if digest(configuration) != image["config"]["digest"]:
    raise RuntimeError("image configuration digest mismatch")
if len(configuration) != image["config"]["size"]:
    raise RuntimeError("image configuration size mismatch")
configuration = json.loads(configuration)
if configuration.get("architecture") != a.arch or configuration.get("os") != "linux":
    raise RuntimeError("image configuration does not match the requested platform")
root = a.out.resolve()
marker = root / ".oci-manifest.json"
if root.exists() and any(root.iterdir()):
    if marker.exists() and json.loads(marker.read_text())["manifest"] == image_digest:
        print(f"Existing root retained: {root} ({image_digest})")
        raise SystemExit(0)
    raise RuntimeError("destination is nonempty; choose a fresh disposable directory")
a.cache.mkdir(parents=True, exist_ok=True)
layers = []
for layer in image["layers"]:
    expected = layer["digest"]
    if not expected.startswith("sha256:"):
        raise RuntimeError("unsupported layer digest")
    path = a.cache / expected.split(":", 1)[1]
    if not path.exists() or digest(path.read_bytes()) != expected:
        temporary = path.with_suffix(".part")
        h = hashlib.sha256()
        with urllib.request.urlopen(urllib.request.Request(base + "/blobs/" + expected, headers=headers)) as src, temporary.open("wb") as dst:
            while block := src.read(1 << 20):
                h.update(block)
                dst.write(block)
        if "sha256:" + h.hexdigest() != expected:
            raise RuntimeError("layer digest mismatch: " + expected)
        temporary.replace(path)
    if path.stat().st_size != layer["size"]:
        raise RuntimeError("layer size mismatch")
    layers.append(path)
root.mkdir(parents=True, exist_ok=True)


def contained(path):
    if not path.resolve().is_relative_to(root):
        raise RuntimeError("layer path escapes its root: " + str(path))
    return path


def remove(path):
    contained(path)
    if path.is_symlink() or path.is_file():
        path.unlink()
    elif path.is_dir():
        shutil.rmtree(path)


for path in layers:
    with tarfile.open(path, "r:*") as archive:
        members = archive.getmembers()
        # Whiteouts apply to previous layers, before extracting this layer.
        for m in members:
            name = posixpath.basename(m.name)
            parent = contained(root / posixpath.dirname(m.name))
            if name == ".wh..wh..opq" and parent.is_dir():
                for child in parent.iterdir():
                    remove(child)
            elif name.startswith(".wh."):
                remove(parent / name[4:])
        keep = []
        for m in members:
            if posixpath.basename(m.name).startswith(".wh.") or m.isdev():
                continue
            contained(root / m.name)
            if m.issym() and m.linkname.startswith("/"):
                m.linkname = posixpath.relpath(m.linkname.lstrip("/"), posixpath.dirname(m.name) or ".")
            elif m.islnk():
                m.linkname = m.linkname.lstrip("/")
            keep.append(m)
        archive.extractall(root, members=keep, filter="data")
marker.write_text(json.dumps(dict(image=a.image, architecture=a.arch, index=index_digest,
    manifest=image_digest, layers=image["layers"], config=image["config"],
    environment=configuration.get("config", {}).get("Env", [])), indent=2) + "\n")
print(f"Prepared {root}: {image_digest}")
