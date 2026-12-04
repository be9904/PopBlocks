"""Render the block layout (and LLM-generated concepts) with Blender's Python module.

    .venv/bin/python render.py inputs                 # gray-box inputs: rgb / ids / depth / seg
    .venv/bin/python render.py concept tea_house      # a generated concept
    .venv/bin/python render.py all                    # everything

Gray-box inputs go to inputs/, concept renders to renders/.  Add --scene other.json to use another layout.
"""
import argparse
import colorsys
import json
import math
import os
import sys

import bpy
import bmesh
from mathutils import Euler, Matrix, Vector

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import shapes  # noqa: E402

RES = (1280, 960)
CAM_POS = Vector((6.5, -9.5, 7.0))
CAM_AIM = Vector((0.0, 0.2, 0.6))
TOP_Z = 20.0


# ---------------------------------------------------------------- utilities
def hex_rgb(h):
    h = h.lstrip("#")
    srgb = [int(h[i:i + 2], 16) / 255 for i in (0, 2, 4)]
    return [c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4 for c in srgb]


def id_colour(i, n):
    """Distinct, fixed sRGB colour for block index i (used for ids + seg mask)."""
    r, g, b = colorsys.hsv_to_rgb(i / n, 0.75, 0.95)
    return "#%02x%02x%02x" % (round(r * 255), round(g * 255), round(b * 255))


def reset():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    s = bpy.context.scene
    s.render.engine = "CYCLES"
    s.cycles.device = "CPU"
    s.cycles.samples = 64
    s.cycles.use_denoising = True
    s.render.resolution_x, s.render.resolution_y = RES
    s.render.image_settings.file_format = "PNG"
    s.view_settings.view_transform = "Standard"
    s.world = bpy.data.worlds.new("w")
    s.world.use_nodes = True
    return s


_mats = {}


def material(colour, kind="matte", flat=False):
    key = (colour, kind, flat)
    if key in _mats:
        return _mats[key]
    m = bpy.data.materials.new(f"{colour}_{kind}")
    m.use_nodes = True
    nt = m.node_tree
    rgba = (*hex_rgb(colour), 1)
    if flat:  # pure colour, unaffected by light (segmentation mask)
        nt.nodes.clear()
        e = nt.nodes.new("ShaderNodeEmission")
        e.inputs["Color"].default_value = rgba
        o = nt.nodes.new("ShaderNodeOutputMaterial")
        nt.links.new(e.outputs[0], o.inputs[0])
    else:
        b = nt.nodes["Principled BSDF"]
        b.inputs["Base Color"].default_value = rgba
        b.inputs["Roughness"].default_value = 0.6
        if kind == "metal":
            b.inputs["Metallic"].default_value = 0.9
            b.inputs["Roughness"].default_value = 0.3
        elif kind == "glass":
            b.inputs["Transmission Weight"].default_value = 0.9
            b.inputs["Roughness"].default_value = 0.05
        elif kind == "emit":
            b.inputs["Emission Color"].default_value = rgba
            b.inputs["Emission Strength"].default_value = 2.5
    _mats[key] = m
    return m


def add_obj(name, bm, matrix, mat, smooth=False):
    me = bpy.data.meshes.new(name)
    bm.to_mesh(me)
    bm.free()
    if smooth:
        for p in me.polygons:
            p.use_smooth = True
        me.use_auto_smooth = True
        me.auto_smooth_angle = math.radians(40)
    ob = bpy.data.objects.new(name, me)
    ob.matrix_world = matrix
    me.materials.append(mat)
    bpy.context.scene.collection.objects.link(ob)
    return ob


def torus_bm(R, r, arc_deg, seg=48, tube=12):
    bm = bmesh.new()
    full = arc_deg >= 359.9
    nu = seg if full else seg + 1
    rings = []
    for i in range(nu):
        u = math.radians(arc_deg) * i / seg
        ring = []
        for j in range(tube):
            v = 2 * math.pi * j / tube
            ring.append(bm.verts.new(((R + r * math.cos(v)) * math.cos(u),
                                      (R + r * math.cos(v)) * math.sin(u), r * math.sin(v))))
        rings.append(ring)
    for i in range(seg if full else seg):
        a, b = rings[i], rings[(i + 1) % nu]
        for j in range(tube):
            k = (j + 1) % tube
            bm.faces.new((a[j], b[j], b[k], a[k]))
    if not full:
        bm.faces.new(reversed(rings[0]))
        bm.faces.new(rings[-1])
    return bm


AXIS_ROT = {"z": Matrix.Identity(4),
            "y": Matrix.Rotation(-math.pi / 2, 4, "X"),   # local z -> +y
            "x": Matrix.Rotation(math.pi / 2, 4, "Y")}    # local z -> +x


def build_part(part, parent, name, flat_colour=None):
    t = part["t"]
    T = Matrix.Translation(part["p"])
    rot = part.get("rot", [0, 0, 0])
    Rm = Euler([math.radians(v) for v in rot], "XYZ").to_matrix().to_4x4()
    S = Matrix.Identity(4)
    A = Matrix.Identity(4)
    bm = bmesh.new()
    smooth = True
    if t == "box":
        bmesh.ops.create_cube(bm, size=1.0)
        S = Matrix.Diagonal((*part["s"], 1))
        smooth = False
    elif t == "cyl":
        bmesh.ops.create_cone(bm, cap_ends=True, segments=40, radius1=part["r"],
                              radius2=part.get("r2", part["r"]), depth=part["h"])
        A = AXIS_ROT[part.get("axis", "z")]
    elif t == "sph":
        bmesh.ops.create_uvsphere(bm, u_segments=32, v_segments=16, radius=part["r"])
        S = Matrix.Diagonal((*part.get("s", [1, 1, 1]), 1))
    elif t == "tor":
        bm.free()
        bm = torus_bm(part["R"], part["r"], part.get("arc", 360))
    else:
        raise ValueError(t)
    if flat_colour:
        mat = material(flat_colour, flat=True)
    else:
        mat = material(part.get("c", "#bbbbbb"), part.get("m", "matte"))
    return add_obj(name, bm, parent @ T @ Rm @ A @ S, mat, smooth)


def block_matrix(b):
    return Matrix.Translation((b["pos"][0], b["pos"][1], 0)) @ Matrix.Rotation(math.radians(b["yaw"]), 4, "Z")


def add_label(b, M):
    w, d, h = b["size"]
    cu = bpy.data.curves.new(b["id"], "FONT")
    cu.body = b["id"]
    cu.align_x, cu.align_y = "CENTER", "CENTER"
    cu.size = min(0.32, 0.5 * w, 0.75 * d)
    ob = bpy.data.objects.new("label_" + b["id"], cu)
    ob.matrix_world = M @ Matrix.Translation((0, 0, h + 0.004))
    cu.materials.append(material("#101010"))
    bpy.context.scene.collection.objects.link(ob)


# ---------------------------------------------------------------- scene build
def build(scene_def, mode, concept=None):
    """mode: graybox | ids | seg | concept"""
    s = reset()
    _mats.clear()
    W, D = scene_def["venue"]["size"]
    flat = mode == "seg"
    blocks = scene_def["blocks"]
    n = len(blocks)

    # board / floor
    floor_c = concept["env"]["floor"] if concept else "#aeb4b8"
    bm = bmesh.new()
    bmesh.ops.create_cube(bm, size=1.0)
    add_obj("board", bm, Matrix.Translation((0, 0, -0.05)) @ Matrix.Diagonal((W, D, 0.1, 1)),
            material("#282828" if flat else floor_c, flat=flat))

    if concept:  # walls only for the styled render; the physical board has none
        wall_c = concept["env"]["wall"]
        H = scene_def["venue"]["wall_height"]
        for side in scene_def["venue"].get("walls", []):
            bm = bmesh.new()
            bmesh.ops.create_cube(bm, size=1.0)
            if side == "back":
                M = Matrix.Translation((0, D / 2 + 0.05, H / 2 - 0.05)) @ Matrix.Diagonal((W + 0.2, 0.1, H + 0.1, 1))
            else:
                M = Matrix.Translation((-W / 2 - 0.05, 0, H / 2 - 0.05)) @ Matrix.Diagonal((0.1, D, H + 0.1, 1))
            add_obj("wall_" + side, bm, M, material(wall_c))

    for i, b in enumerate(blocks):
        M = block_matrix(b)
        w, d, h = b["size"]
        if mode == "concept" and b["id"] in concept["objects"]:
            for k, part in enumerate(shapes.expand(concept["objects"][b["id"]]["parts"])):
                build_part(part, M, f"{b['id']}_{k}")
            continue
        colour = {"graybox": "#e9e9e6", "ids": id_colour(i, n), "seg": id_colour(i, n)}.get(mode, "#e9e9e6")
        box = {"t": "box", "p": [0, 0, h / 2], "s": [w, d, h], "c": colour}
        build_part(box, M, b["id"], flat_colour=colour if flat else None)
        if mode == "ids":
            add_label(b, M)

    # light
    bg = s.world.node_tree.nodes["Background"]
    if flat:
        bg.inputs[0].default_value = (0, 0, 0, 1)
        s.cycles.samples = 1
        s.cycles.use_denoising = False
        s.cycles.filter_width = 0.01
    else:
        bg.inputs[0].default_value = (0.9, 0.92, 0.95, 1)
        bg.inputs[1].default_value = 0.75
        sun = bpy.data.lights.new("sun", "SUN")
        sun.energy = 2.2
        sun.angle = math.radians(12)
        so = bpy.data.objects.new("sun", sun)
        so.rotation_euler = Euler((math.radians(50), 0, math.radians(-35)))
        s.collection.objects.link(so)
    return s


def set_camera(s, view, scene_def):
    for o in [o for o in s.collection.objects if o.type == "CAMERA"]:
        bpy.data.objects.remove(o)
    cam = bpy.data.cameras.new(view)
    ob = bpy.data.objects.new("cam_" + view, cam)
    s.collection.objects.link(ob)
    s.camera = ob
    if view == "persp":
        cam.lens = 32
        ob.location = CAM_POS
        ob.rotation_euler = (CAM_AIM - CAM_POS).to_track_quat("-Z", "Y").to_euler()
        dist = (CAM_AIM - CAM_POS).length
        return dist - 6.5, dist + 7.0
    cam.type = "ORTHO"
    cam.ortho_scale = scene_def["venue"]["size"][0] * 1.12
    ob.location = (0, 0, TOP_Z)
    return TOP_Z - scene_def["venue"]["wall_height"], TOP_Z + 0.1


def render(s, path):
    s.render.filepath = path
    bpy.ops.render.render(write_still=True)
    print("wrote", os.path.relpath(path, HERE))


def render_depth(s, path, near, far):
    """16-bit depth map, near = white (the ControlNet convention)."""
    bpy.context.view_layer.use_pass_z = True
    s.use_nodes = True
    nt = s.node_tree
    nt.nodes.clear()
    rl = nt.nodes.new("CompositorNodeRLayers")
    mr = nt.nodes.new("CompositorNodeMapRange")
    mr.use_clamp = True
    mr.inputs["From Min"].default_value = near
    mr.inputs["From Max"].default_value = far
    mr.inputs["To Min"].default_value = 1.0
    mr.inputs["To Max"].default_value = 0.0
    out = nt.nodes.new("CompositorNodeComposite")
    nt.links.new(rl.outputs["Depth"], mr.inputs["Value"])
    nt.links.new(mr.outputs[0], out.inputs["Image"])
    s.render.image_settings.color_mode = "BW"
    s.render.image_settings.color_depth = "16"
    s.view_settings.view_transform = "Raw"
    s.cycles.samples = 1
    s.cycles.use_denoising = False
    render(s, path)


# ---------------------------------------------------------------- entry points
def render_inputs(scene_def, out):
    meta = {"scene": scene_def["name"], "resolution": RES, "views": {}, "seg_palette": {"background": "#000000", "board": "#282828"}}
    n = len(scene_def["blocks"])
    for i, b in enumerate(scene_def["blocks"]):
        meta["seg_palette"][b["id"]] = id_colour(i, n)
    for mode in ("graybox", "ids", "seg"):
        s = build(scene_def, mode)
        for view in ("persp", "top"):
            near, far = set_camera(s, view, scene_def)
            render(s, os.path.join(out, f"{view}_{mode}.png"))
            meta["views"][view] = {"depth_near_m": round(near, 3), "depth_far_m": round(far, 3)}
    for view in ("persp", "top"):
        s = build(scene_def, "graybox")
        near, far = set_camera(s, view, scene_def)
        render_depth(s, os.path.join(out, f"{view}_depth.png"), near, far)
    meta["views"]["persp"].update(camera_pos=list(CAM_POS), camera_aim=list(CAM_AIM), lens_mm=32)
    meta["views"]["top"].update(ortho_width_m=scene_def["venue"]["size"][0] * 1.12)
    with open(os.path.join(out, "meta.json"), "w") as f:
        json.dump(meta, f, indent=2)
    bpy.ops.wm.save_as_mainfile(filepath=os.path.join(out, "graybox.blend"))


def render_concept(scene_def, name, out):
    concept = shapes.load(os.path.join(HERE, "concepts", name + ".json"))
    s = build(scene_def, "concept", concept)
    for view in ("persp", "top"):
        set_camera(s, view, scene_def)
        render(s, os.path.join(out, f"{view}_{name}.png"))
    bpy.ops.wm.save_as_mainfile(filepath=os.path.join(out, f"{name}.blend"))


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("what", choices=["inputs", "concept", "all"])
    ap.add_argument("name", nargs="?")
    ap.add_argument("--scene", default=os.path.join(HERE, "scene.json"))
    ap.add_argument("--out", default=None, help="output folder (default: inputs/ or renders/)")
    a = ap.parse_args()
    scene_def = shapes.load_scene(a.scene)
    if a.what in ("inputs", "all"):
        out = a.out or os.path.join(HERE, "inputs")
        os.makedirs(out, exist_ok=True)
        render_inputs(scene_def, out)
    if a.what in ("concept", "all"):
        out = a.out or os.path.join(HERE, "renders")
        os.makedirs(out, exist_ok=True)
        names = [a.name] if a.name else sorted(f[:-5] for f in os.listdir(os.path.join(HERE, "concepts")) if f.endswith(".json"))
        for nme in names:
            render_concept(scene_def, nme, out)
