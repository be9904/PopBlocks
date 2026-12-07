#!/usr/bin/env python3
"""Convert generated objects into files you can drop into the Unity project (Assets/...).

  # every object of a server job (downloads from the running genserver)
  python to_unity.py job j0003 --dest ../../Assets/Generated/cozy_book
  # single files: shape programs (.json) or meshes (.glb)
  python to_unity.py files out/files/3f2a....json out/files/9c1d....glb --dest ../../Assets/Generated/test
  # a blockstage concept file (all its objects)
  python to_unity.py concept ../blockstage/concepts/tea_house.json --dest ../../Assets/Generated/tea_house

Formats (--format, default "obj,glb"):
  obj  Wavefront OBJ + MTL: Unity imports it with no package (colours come from the MTL).
  glb  binary glTF: Unity imports it once the glTFast package is installed (com.unity.cloud.gltfast);
       textured TRELLIS meshes should use this.
Shape programs are meshed here (same tessellation as the Unity runtime builder).
A .glb -> .obj conversion needs `pip install trimesh` (skipped with a note otherwise).

Orientation: the object's front (blockstage -y) ends up facing Unity -Z, i.e. towards the
person standing at row R1, the same as the runtime builder. TRELLIS meshes have no known front.
A manifest.json with id, label, prompt and file names is written next to the files.
"""
import argparse
import json
import os
import re
import sys
import urllib.request

import meshing


def slug(text, n=28):
    s = re.sub(r"[^A-Za-z0-9]+", "_", text or "").strip("_")
    return (s[:n] or "object").lower()


def fetch(url):
    with urllib.request.urlopen(url, timeout=60) as r:
        return r.read()


def shape_files(obj, base, formats):
    out = []
    groups = meshing.build(obj["parts"])
    if "obj" in formats:
        out.append(meshing.write_obj(base + ".obj", groups, obj.get("label", "object")))
        out.append(base + ".mtl")
    if "glb" in formats:
        out.append(meshing.write_glb(base + ".glb", groups, obj.get("label", "object")))
    return out


def glb_files(glb_bytes, base, formats):
    out = []
    if "glb" in formats:
        with open(base + ".glb", "wb") as f:
            f.write(glb_bytes)
        out.append(base + ".glb")
    if "obj" in formats:
        try:
            import io
            import numpy as np
            import trimesh
        except ImportError:
            print("   (obj skipped: pip install trimesh numpy to convert .glb to .obj; or install glTFast in Unity)")
            return out
        scene = trimesh.load(io.BytesIO(glb_bytes), file_type="glb", force="scene")
        if isinstance(scene, trimesh.Scene):
            mesh = scene.to_geometry() if hasattr(scene, "to_geometry") else scene.dump(concatenate=True)
        else:
            mesh = scene
        # glTF (front +Z) -> our OBJ frame (front -Z after Unity's import): turn 180 degrees about Y
        mesh.apply_transform(np.diag([-1.0, 1.0, -1.0, 1.0]))
        folder = os.path.dirname(base)
        name = os.path.basename(base)
        data = trimesh.exchange.obj.export_obj(mesh, include_texture=True, return_texture=True,
                                               mtl_name=name + ".mtl")
        text, extra = data if isinstance(data, tuple) else (data, {})
        extra = dict(extra or {})
        # trimesh names textures material_0.png etc.: prefix them so objects don't overwrite each other
        renames = {f: f"{name}_{f}" for f in extra if not f.endswith(".mtl")}
        with open(base + ".obj", "w", encoding="utf-8") as f:
            f.write(text)
        out.append(base + ".obj")
        for fname, blob in extra.items():
            if fname.endswith(".mtl"):
                mtl = blob.decode("utf-8", "replace")
                for old_name, new_name in renames.items():
                    mtl = mtl.replace(old_name, new_name)
                blob = mtl.encode("utf-8")
            target = os.path.join(folder, renames.get(fname, fname))
            with open(target, "wb") as f:
                f.write(blob)
            out.append(target)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    j = sub.add_parser("job", help="all objects of a genserver job")
    j.add_argument("job_id")
    j.add_argument("--server", default="http://127.0.0.1:8765")
    fl = sub.add_parser("files", help="local .json shape programs or .glb meshes")
    fl.add_argument("paths", nargs="+")
    c = sub.add_parser("concept", help="a blockstage concepts/<name>.json file")
    c.add_argument("path")
    for p in (j, fl, c):
        p.add_argument("--dest", required=True, help="output folder, e.g. ../../Assets/Generated/<name>")
        p.add_argument("--format", default="obj,glb")
    a = ap.parse_args()
    formats = set(x.strip() for x in a.format.split(","))
    os.makedirs(a.dest, exist_ok=True)
    manifest = {"source": a.cmd, "objects": []}
    items = []  # (id, label, prompt, kind, payload)

    if a.cmd == "job":
        job = json.loads(fetch(f"{a.server.rstrip('/')}/jobs/{a.job_id}").decode("utf-8"))
        manifest.update(job_id=job["job_id"], prompt=job["prompt"], title=job.get("title"), env=job.get("env"),
                        mode=job["mode"])
        for o in job["objects"]:
            if o["status"] != "done":
                print(f"skip {o['id']}: {o['status']} {o.get('error') or ''}")
                continue
            urls = o["urls"]
            if o["kind"] == "shape" and "json" in urls:
                items.append((o["id"], o["label"], o["prompt"], "shape", json.loads(fetch(urls["json"]).decode("utf-8"))))
            elif "glb" in urls:
                items.append((o["id"], o["label"], o["prompt"], "glb", fetch(urls["glb"])))
    elif a.cmd == "files":
        for p in a.paths:
            stem = os.path.splitext(os.path.basename(p))[0]
            if p.endswith(".json"):
                with open(p, encoding="utf-8") as f:
                    obj = json.load(f)
                items.append((stem, obj.get("label", stem), obj.get("prompt", ""), "shape", obj))
            elif p.endswith(".glb"):
                with open(p, "rb") as f:
                    items.append((stem, stem, "", "glb", f.read()))
            else:
                print("skip (not .json/.glb):", p)
    else:
        with open(a.path, encoding="utf-8") as f:
            concept = json.load(f)
        manifest.update(prompt=concept.get("prompt"), title=concept.get("title"), env=concept.get("env"))
        for bid, obj in concept.get("objects", {}).items():
            items.append((bid, obj.get("label", bid), obj.get("prompt", ""), "shape", obj))

    for oid, label, prompt, kind, payload in items:
        base = os.path.join(a.dest, f"{slug(oid, 12)}_{slug(label)}")
        files = shape_files(payload, base, formats) if kind == "shape" else glb_files(payload, base, formats)
        manifest["objects"].append({"id": oid, "label": label, "prompt": prompt, "kind": kind,
                                    "files": [os.path.basename(x) for x in files]})
        print(f"{oid:<8} {label[:40]:<40} -> {', '.join(os.path.basename(x) for x in files)}")
    with open(os.path.join(a.dest, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, ensure_ascii=False, indent=1)
    print(f"wrote {len(items)} object(s) to {os.path.abspath(a.dest)}")
    return 0 if items else 1


if __name__ == "__main__":
    sys.exit(main())
