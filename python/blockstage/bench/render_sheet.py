"""Render every benchmark result from the same camera and paste a comparison sheet.
Run: ../.venv/bin/python render_sheet.py      (needs bpy; writes out/tiles/*.png and out/comparison.png)
"""
import json, math, os, sys
HERE = os.path.dirname(os.path.abspath(__file__)); ROOT = os.path.dirname(HERE)
sys.path.insert(0, ROOT)
import bpy
from mathutils import Euler, Matrix, Vector
import render as R
import shapes
from PIL import Image, ImageDraw, ImageFont

OUT = os.path.join(HERE, "out"); TILES = os.path.join(OUT, "tiles"); os.makedirs(TILES, exist_ok=True)
P = json.load(open(os.path.join(HERE, "prompts.json")))
TILE = 448
# column key -> (title, folder of GLBs or None, yaw correction in degrees so the front faces the camera)
METHODS = [("claude", "Claude shape program", None, 0),
           ("trellis_text", "TRELLIS text-xlarge (text→3D)", "trellis_text", 0),
           ("trellis_img", "FLUX.2 klein → TRELLIS image-large", "trellis_img", 0)]
YAW = json.load(open(os.path.join(HERE, "yaw.json"))) if os.path.exists(os.path.join(HERE, "yaw.json")) else {}


def stage():
    s = R.reset(); R._mats.clear()
    s.render.resolution_x = s.render.resolution_y = TILE
    s.cycles.samples = 48
    bg = s.world.node_tree.nodes["Background"]
    bg.inputs[0].default_value = (0.8, 0.82, 0.85, 1); bg.inputs[1].default_value = 0.8
    sun = bpy.data.lights.new("sun", "SUN"); sun.energy = 2.2; sun.angle = math.radians(12)
    so = bpy.data.objects.new("sun", sun); so.rotation_euler = Euler((math.radians(50), 0, math.radians(-35)))
    s.collection.objects.link(so)
    import bmesh
    bm = bmesh.new(); bmesh.ops.create_cube(bm, size=1.0)
    R.add_obj("floor", bm, Matrix.Translation((0, 0, -0.05)) @ Matrix.Diagonal((12, 12, 0.1, 1)), R.material("#8d9196"))
    cam = bpy.data.cameras.new("c"); cam.lens = 46
    co = bpy.data.objects.new("c", cam); s.collection.objects.link(co); s.camera = co
    pos, aim = Vector((2.5, -3.9, 2.5)), Vector((0, 0, 1.0))
    co.location = pos; co.rotation_euler = (aim - pos).to_track_quat("-Z", "Y").to_euler()
    return s


def add_glb(path, yaw):
    before = set(bpy.data.objects)
    bpy.ops.import_scene.gltf(filepath=path)
    objs = [o for o in bpy.data.objects if o not in before]
    meshes = [o for o in objs if o.type == "MESH"]
    for o in meshes:  # meshes exported with vertex colours only (some exporters) have no material
        if not o.data.materials and o.data.color_attributes:
            m = bpy.data.materials.new("vc"); m.use_nodes = True
            a = m.node_tree.nodes.new("ShaderNodeVertexColor"); a.layer_name = o.data.color_attributes[0].name
            m.node_tree.links.new(a.outputs["Color"], m.node_tree.nodes["Principled BSDF"].inputs["Base Color"])
            o.data.materials.append(m)
    root = bpy.data.objects.new("root", None); bpy.context.scene.collection.objects.link(root)
    for o in objs:
        if o.parent is None:
            o.parent = root
    root.rotation_euler = (0, 0, math.radians(yaw))
    bpy.context.view_layer.update()
    pts = [o.matrix_world @ Vector(c) for o in meshes for c in o.bound_box]
    lo = Vector([min(p[i] for p in pts) for i in range(3)]); hi = Vector([max(p[i] for p in pts) for i in range(3)])
    size = hi - lo
    k = min(1.6 / max(size.x, 1e-6), 2.4 / max(size.z, 1e-6), 1.6 / max(size.y, 1e-6))   # fit a double block's width
    root.scale = (k, k, k)
    c = (lo + hi) / 2
    root.location = (-c.x * k, -c.y * k, -lo.z * k)


def tile(key, method, folder, style, oid):
    path = os.path.join(TILES, f"{method}_{key}.png")
    s = stage()
    if method == "claude":
        c = shapes.load(os.path.join(HERE, "concepts_bench", f"bench_{style}.json"))
        if oid not in c["objects"]:
            return None
        for i, part in enumerate(shapes.expand(c["objects"][oid]["parts"])):
            R.build_part(part, Matrix.Identity(4), f"p{i}")
    else:
        glb = os.path.join(OUT, folder, f"{key}.glb")
        if not os.path.exists(glb):
            return None
        add_glb(glb, YAW.get(f"{method}_{key}", YAW.get(method, 0)))
    s.render.filepath = path
    bpy.ops.render.render(write_still=True)
    return path


def font(sz):
    for f in ("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"):
        if os.path.exists(f):
            return ImageFont.truetype(f, sz)
    return ImageFont.load_default()


def main(only=None):
    times = {}
    for m in ("claude", "trellis_text", "trellis_img", "klein"):
        p = os.path.join(OUT, f"times_{m}.json")
        times[m] = json.load(open(p)) if os.path.exists(p) else {}
    keys = [(st, o) for st in P["styles"] for o in P["objects"]]
    cols = [("klein_img", "FLUX.2 klein image (2D, input of last column)")] + [(m[0], m[1]) for m in METHODS]
    head, left = 56, 150
    sheet = Image.new("RGB", (left + TILE * len(cols), head + TILE * len(keys)), "#ffffff")
    d = ImageDraw.Draw(sheet); f1, f2 = font(17), font(15)
    for ci, (_, title) in enumerate(cols):
        d.text((left + ci * TILE + 8, 18), title, fill="#111111", font=f1)
    for ri, (st, o) in enumerate(keys):
        key = f"{st}_{o}"; y = head + ri * TILE
        d.text((10, y + 12), f"{st}\n{o}", fill="#111111", font=f1)
        kp = os.path.join(OUT, "klein_img", key + ".png")
        if os.path.exists(kp):
            sheet.paste(Image.open(kp).convert("RGB").resize((TILE, TILE)), (left, y))
            t = times["klein"].get(key)
            if t: d.text((left + 8, y + TILE - 24), f"{t} s", fill="#111111", font=f2)
        for ci, (method, _, folder, _) in enumerate(METHODS):
            if only and method not in only and os.path.exists(os.path.join(TILES, f"{method}_{key}.png")):
                tp = os.path.join(TILES, f"{method}_{key}.png")
            else:
                tp = tile(key, method, folder, st, o)
            x = left + (ci + 1) * TILE
            if tp:
                sheet.paste(Image.open(tp).convert("RGB"), (x, y))
                t = times[method].get(key)
                if t is not None:
                    d.text((x + 8, y + TILE - 24), f"{t} s" if not isinstance(t, dict) else " · ".join(f"{k} {v}" for k, v in t.items()), fill="#111111", font=f2)
            else:
                d.text((x + 8, y + TILE // 2), "(no result)", fill="#888888", font=f2)
    sheet.save(os.path.join(OUT, "comparison.png"))
    print("wrote", os.path.join(OUT, "comparison.png"), sheet.size)


if __name__ == "__main__":
    main(only=sys.argv[1:] or None)
