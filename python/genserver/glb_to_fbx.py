"""GLB -> FBX with Blender, textures embedded in the FBX (Unity imports them with the model).

genserver.py runs this after all 3D files of a request are saved. Either way works:
  blender -b --factory-startup -P glb_to_fbx.py -- jobs.json       (a Blender install, 3.6 or newer)
  python3 glb_to_fbx.py jobs.json                                   (a Python with the bpy module: pip install bpy)

jobs.json: [{"in": "a.glb", "out": "a.fbx"}, ...]
One JSON line per job on stdout: {"index": 0, "ok": true, "out": "a.fbx", "seconds": 0.4} (or "error").

Axes: glTF is +Y up with the front towards +Z. Blender's glTF importer turns that into +Z up / front towards -Y,
and the FBX export below writes +Y up / -Z forward, which Unity reads back with the front towards +Z again,
the same way a .glb looks after glTFast. So the same yaw (180) makes both face the entrance.
"""
import json
import os
import sys
import time

import bpy


def args():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    if not argv:
        sys.exit("usage: glb_to_fbx.py jobs.json")
    return argv[0]


def emit(rec):
    # Blender prints its own messages on stdout too; ours are the lines starting with "{"
    print(json.dumps(rec, ensure_ascii=False), flush=True)


def convert(src, dst):
    bpy.ops.wm.read_factory_settings(use_empty=True)          # empty scene, no default cube / camera / light
    bpy.ops.import_scene.gltf(filepath=src)
    for img in bpy.data.images:                                  # make sure every texture can be embedded
        if img.source == "FILE" and not img.packed_file and img.has_data:
            try:
                img.pack()
            except RuntimeError:
                pass
    os.makedirs(os.path.dirname(os.path.abspath(dst)), exist_ok=True)
    bpy.ops.export_scene.fbx(
        filepath=dst,
        use_selection=False,
        object_types={"MESH", "EMPTY", "ARMATURE"},
        apply_unit_scale=True,
        apply_scale_options="FBX_SCALE_ALL",   # 1 Blender metre = 1 Unity unit
        axis_forward="-Z", axis_up="Y",
        path_mode="COPY", embed_textures=True,  # textures inside the .fbx
        add_leaf_bones=False, bake_anim=False,
        mesh_smooth_type="FACE",
    )


def main():
    with open(args(), encoding="utf-8") as f:
        jobs = json.load(f)
    failed = 0
    for i, job in enumerate(jobs):
        rec = {"index": i, "ok": False, "out": job["out"]}
        t = time.time()
        try:
            convert(job["in"], job["out"])
            if not os.path.isfile(job["out"]) or os.path.getsize(job["out"]) == 0:
                raise RuntimeError("Blender wrote no file")
            rec.update(ok=True, seconds=round(time.time() - t, 2), bytes=os.path.getsize(job["out"]))
        except Exception as e:  # one bad file must not stop the others
            rec["error"] = f"{type(e).__name__}: {e}"
            failed += 1
        emit(rec)
    sys.exit(1 if jobs and failed == len(jobs) else 0)


if __name__ == "__main__":
    main()
