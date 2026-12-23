#!/usr/bin/env python3
"""Writes the licences of all crates in the Windows program: python3 tools/notices.py > THIRD-PARTY-NOTICES.txt"""
import json, pathlib, subprocess, sys

root = pathlib.Path(__file__).resolve().parent.parent
meta = json.loads(subprocess.run(["cargo", "metadata", "--format-version", "1", "--filter-platform", "x86_64-pc-windows-gnu"],
                                 cwd=root, capture_output=True, check=True).stdout)
packages = {p["id"]: p for p in meta["packages"]}
nodes = {n["id"]: n for n in meta["resolve"]["nodes"]}
todo, used = [i for i, p in packages.items() if p["name"] == "meshcore-x"], set()
while todo:
    i = todo.pop()
    if i not in used:
        used.add(i)
        todo += [d["pkg"] for d in nodes[i]["deps"] if any(k["kind"] is None for k in d["dep_kinds"])]

texts, without = {}, []
for p in sorted((packages[i] for i in used if packages[i]["source"]), key=lambda p: p["name"]):
    line = f'{p["name"]} {p["version"]} — {p["license"] or p["license_file"]} — {p["repository"] or "crates.io"}'
    found = {f.read_text(errors="replace").strip() for pattern in ("LICEN[SC]E*", "COPYING*", "NOTICE*", "LICENSES/*")
             for f in pathlib.Path(p["manifest_path"]).parent.glob(pattern) if f.is_file()}
    if not found:
        without.append(line)
    for t in found:
        texts.setdefault(t, []).append(line)

print("MeshCore-X (Rust) contains these libraries. Their licences follow.\n")
for t, lines in sorted(texts.items(), key=lambda x: x[1]):
    print("=" * 100, *lines, "-" * 100, t, "", sep="\n")
print("=" * 100, "These name their licence but bring no text of their own:", *without, sep="\n")
print("\nIcons: Material Design Icons by Pictogrammers, Apache License 2.0 — https://pictogrammers.com")
print(f"{len(used)} packages, {len(texts)} texts, {len(without)} without", file=sys.stderr)
