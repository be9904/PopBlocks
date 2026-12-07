"""Shape program (blockstage SHAPE_SPEC.md) -> triangle mesh -> GLB / OBJ files.

Standard library only. The tessellation and the part transform are the same as
Assets/Scripts/Generation/ShapeProgramBuilder.cs and blockstage/render.py:

    vertex = T(p) * Rot(rot) * AxisRot(axis) * Scale(s) * canonical_vertex

Frames
  blockstage : x right, y back (away from the viewer), z up, object front = -y
  glTF (GLB) : X = x, Y = z, Z = -y   (glTF convention: Y up, asset front = +Z)
  OBJ        : X = -x, Y = z, Z = y   (Unity's OBJ import mirrors X, so in Unity the
               object sits at (x, z, y) with its front towards -Z, like the C# builder)
"""
import json
import math
import struct

CYL_SEG = 24    # segments around a cylinder / cone
SPH_U = 24      # sphere segments around
SPH_V = 12      # sphere rings from pole to pole
TOR_SEG = 32    # torus segments for a full 360 degree ring
TOR_TUBE = 12   # torus tube segments


# ----------------------------------------------------------------- shape program helpers

def expand(parts):
    """Resolve `rep` (dict, or list of dicts for a grid) into individual parts."""
    out = []
    for part in parts:
        reps = part.get("rep")
        if not reps:
            out.append(part)
            continue
        if isinstance(reps, dict):
            reps = [reps]
        idx = [[]]
        for r in reps:
            idx = [i + [k] for i in idx for k in range(max(int(r.get("n", 1)), 0))]
        for combo in idx:
            p = list(part["p"])
            for k, r in zip(combo, reps):
                p = [p[a] + k * r["d"][a] for a in range(3)]
            q = {key: v for key, v in part.items() if key != "rep"}
            q["p"] = p
            out.append(q)
    return out


def rot_matrix(rot_deg):
    """Euler degrees applied X, then Y, then Z (R = Rz*Ry*Rx), same as blockstage/shapes.py."""
    rx, ry, rz = (math.radians(v) for v in rot_deg)
    cx, sx, cy, sy, cz, sz = math.cos(rx), math.sin(rx), math.cos(ry), math.sin(ry), math.cos(rz), math.sin(rz)
    return [[cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx],
            [sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx],
            [-sy, cy * sx, cy * cx]]


AXIS_ROT = {
    "z": [[1, 0, 0], [0, 1, 0], [0, 0, 1]],
    "y": [[1, 0, 0], [0, 0, 1], [0, -1, 0]],   # Rx(-90): local z -> +y
    "x": [[0, 0, 1], [0, 1, 0], [-1, 0, 0]],   # Ry(+90): local z -> +x
}


def _mul(a, b):
    return [[sum(a[i][k] * b[k][j] for k in range(3)) for j in range(3)] for i in range(3)]


def _apply(m, v):
    return [m[0][0] * v[0] + m[0][1] * v[1] + m[0][2] * v[2],
            m[1][0] * v[0] + m[1][1] * v[1] + m[1][2] * v[2],
            m[2][0] * v[0] + m[2][1] * v[1] + m[2][2] * v[2]]


def hex_rgb(c, default=(0.73, 0.73, 0.73)):
    try:
        c = c.lstrip("#")
        return tuple(int(c[i:i + 2], 16) / 255.0 for i in (0, 2, 4))
    except Exception:
        return default


# ----------------------------------------------------------------- canonical primitives
# Each returns (vertices, triangles). Triangles are wound so that cross(b-a, c-a)
# points out of the solid (right-handed blockstage frame).

def _box():
    faces = [((1, 0, 0), (0, 1, 0), (0, 0, 1)), ((-1, 0, 0), (0, 0, 1), (0, 1, 0)),
             ((0, 1, 0), (0, 0, 1), (1, 0, 0)), ((0, -1, 0), (1, 0, 0), (0, 0, 1)),
             ((0, 0, 1), (1, 0, 0), (0, 1, 0)), ((0, 0, -1), (0, 1, 0), (1, 0, 0))]
    v, t = [], []
    for n, u, w in faces:
        base = len(v)
        for su, sw in ((-1, -1), (1, -1), (1, 1), (-1, 1)):
            v.append([0.5 * n[k] + 0.5 * su * u[k] + 0.5 * sw * w[k] for k in range(3)])
        t += [(base, base + 1, base + 2), (base, base + 2, base + 3)]
    return v, t


def _frustum(r1, r2, h, seg=CYL_SEG):
    """Along z: radius r1 at z=-h/2, r2 at z=+h/2."""
    v, t = [], []
    ang = [2 * math.pi * i / seg for i in range(seg)]
    b0 = len(v)
    v += [[r1 * math.cos(a), r1 * math.sin(a), -h / 2] for a in ang]
    t0 = len(v)
    v += [[r2 * math.cos(a), r2 * math.sin(a), h / 2] for a in ang]
    for i in range(seg):
        j = (i + 1) % seg
        if r1 > 1e-9:
            t.append((b0 + i, b0 + j, t0 + j))
        if r2 > 1e-9:
            t.append((b0 + i, t0 + j, t0 + i))
    if r1 > 1e-9:  # bottom cap, own vertices so it shades flat
        c = len(v)
        v.append([0, 0, -h / 2])
        v += [[r1 * math.cos(a), r1 * math.sin(a), -h / 2] for a in ang]
        for i in range(seg):
            t.append((c, c + 1 + (i + 1) % seg, c + 1 + i))
    if r2 > 1e-9:
        c = len(v)
        v.append([0, 0, h / 2])
        v += [[r2 * math.cos(a), r2 * math.sin(a), h / 2] for a in ang]
        for i in range(seg):
            t.append((c, c + 1 + i, c + 1 + (i + 1) % seg))
    return v, t


def _sphere(r, nu=SPH_U, nv=SPH_V):
    v = [[0, 0, -r]]
    for j in range(1, nv):
        phi = -math.pi / 2 + math.pi * j / nv
        v += [[r * math.cos(phi) * math.cos(2 * math.pi * i / nu),
               r * math.cos(phi) * math.sin(2 * math.pi * i / nu), r * math.sin(phi)] for i in range(nu)]
    v.append([0, 0, r])
    top = len(v) - 1
    t = []
    ring = lambda j, i: 1 + (j - 1) * nu + (i % nu)
    for i in range(nu):
        t.append((0, ring(1, i + 1), ring(1, i)))
    for j in range(1, nv - 1):
        for i in range(nu):
            a, b, c, d = ring(j, i), ring(j, i + 1), ring(j + 1, i + 1), ring(j + 1, i)
            t += [(a, b, c), (a, c, d)]
    for i in range(nu):
        t.append((ring(nv - 1, i), ring(nv - 1, i + 1), top))
    return v, t


def _torus(R, r, arc_deg=360.0, tube=TOR_TUBE):
    full = arc_deg >= 359.9
    seg = TOR_SEG if full else max(2, int(math.ceil(TOR_SEG * arc_deg / 360.0)))
    nu = seg if full else seg + 1
    arc = math.radians(360.0 if full else arc_deg)
    v, t = [], []
    for i in range(nu):
        u = arc * i / seg
        for j in range(tube):
            w = 2 * math.pi * j / tube
            v.append([(R + r * math.cos(w)) * math.cos(u), (R + r * math.cos(w)) * math.sin(u), r * math.sin(w)])
    for i in range(seg):
        i2 = (i + 1) % nu
        for j in range(tube):
            j2 = (j + 1) % tube
            a, b, c, d = i * tube + j, i2 * tube + j, i2 * tube + j2, i * tube + j2
            t += [(a, b, c), (a, c, d)]
    if not full:
        for end, u in ((0, 0.0), (1, arc)):
            c = len(v)
            v.append([R * math.cos(u), R * math.sin(u), 0])
            v += [[(R + r * math.cos(2 * math.pi * j / tube)) * math.cos(u),
                   (R + r * math.cos(2 * math.pi * j / tube)) * math.sin(u),
                   r * math.sin(2 * math.pi * j / tube)] for j in range(tube)]
            for j in range(tube):
                a, b = c + 1 + j, c + 1 + (j + 1) % tube
                t.append((c, a, b) if end == 0 else (c, b, a))
    return v, t


def part_mesh(part):
    """One part -> (vertices in the blockstage frame, triangles)."""
    kind = part.get("t")
    S = [1.0, 1.0, 1.0]
    A = AXIS_ROT["z"]
    if kind == "box":
        v, t = _box()
        S = [float(x) for x in part["s"]]
    elif kind == "cyl":
        r = float(part["r"])
        v, t = _frustum(r, float(part.get("r2", r)), float(part["h"]))
        A = AXIS_ROT.get(part.get("axis", "z"), AXIS_ROT["z"])
    elif kind == "sph":
        v, t = _sphere(float(part["r"]))
        S = [float(x) for x in part.get("s", [1, 1, 1])]
    elif kind == "tor":
        v, t = _torus(float(part["R"]), float(part["r"]), float(part.get("arc", 360)))
    else:
        raise ValueError(f"unknown part type {kind!r}")
    M = _mul(rot_matrix(part.get("rot") or [0, 0, 0]), A)
    p = [float(x) for x in part["p"]]
    out = []
    for x in v:
        q = _apply(M, [x[0] * S[0], x[1] * S[1], x[2] * S[2]])
        out.append([q[0] + p[0], q[1] + p[1], q[2] + p[2]])
    return out, t


def material_key(part):
    m = part.get("m", "matte")
    if m not in ("matte", "metal", "glass", "emit"):
        m = "matte"
    return (part.get("c", "#bbbbbb").lower(), m)


def build(parts, skipped=None):
    """Shape program -> {material_key: (vertices, triangles)} in the blockstage frame.
    Parts with missing or bad fields are skipped (their errors go to `skipped` if given)."""
    groups = {}
    for i, part in enumerate(expand(parts)):
        try:
            v, t = part_mesh(part)
        except Exception as e:
            if skipped is not None:
                skipped.append(f"part {i}: {type(e).__name__}: {e}")
            continue
        gv, gt = groups.setdefault(material_key(part), ([], []))
        base = len(gv)
        gv += v
        gt += [(a + base, b + base, c + base) for a, b, c in t]
    return groups


def bounds(groups):
    lo, hi = [1e9] * 3, [-1e9] * 3
    for v, _ in groups.values():
        for p in v:
            for k in range(3):
                lo[k] = min(lo[k], p[k])
                hi[k] = max(hi[k], p[k])
    return lo, hi


# ----------------------------------------------------------------- flat-shaded normals

def _flat(vertices, triangles):
    """Duplicate vertices per triangle and give each its face normal (simple, robust)."""
    pos, nrm = [], []
    for a, b, c in triangles:
        pa, pb, pc = vertices[a], vertices[b], vertices[c]
        e1 = [pb[k] - pa[k] for k in range(3)]
        e2 = [pc[k] - pa[k] for k in range(3)]
        n = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]]
        ln = math.sqrt(sum(x * x for x in n))
        if ln < 1e-12:
            continue
        n = [x / ln for x in n]
        pos += [pa, pb, pc]
        nrm += [n, n, n]
    return pos, nrm


def _smooth(vertices, triangles):
    """Area-weighted vertex normals over shared vertices (what Unity's RecalculateNormals does)."""
    nrm = [[0.0, 0.0, 0.0] for _ in vertices]
    for a, b, c in triangles:
        pa, pb, pc = vertices[a], vertices[b], vertices[c]
        e1 = [pb[k] - pa[k] for k in range(3)]
        e2 = [pc[k] - pa[k] for k in range(3)]
        n = [e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]]
        for i in (a, b, c):
            for k in range(3):
                nrm[i][k] += n[k]
    out = []
    for n in nrm:
        ln = math.sqrt(sum(x * x for x in n)) or 1.0
        out.append([x / ln for x in n])
    return out


# ----------------------------------------------------------------- GLB writer

def _to_gltf(p):
    return [p[0], p[2], -p[1]]


def write_glb(path, groups, name="object"):
    """groups: {(hex colour, material hint): (vertices, triangles)} in the blockstage frame."""
    bin_chunks, buffer_views, accessors, prims, materials = [], [], [], [], []
    offset = 0

    def add_view(data, target):
        nonlocal offset
        pad = (-len(data)) % 4
        bin_chunks.append(data + b"\x00" * pad)
        buffer_views.append({"buffer": 0, "byteOffset": offset, "byteLength": len(data), "target": target})
        offset += len(data) + pad
        return len(buffer_views) - 1

    for (colour, hint), (v, t) in groups.items():
        if not t:
            continue
        pv = [_to_gltf(p) for p in v]   # proper rotation: winding stays outward
        nv = _smooth(pv, t)
        pos = b"".join(struct.pack("<3f", *p) for p in pv)
        nor = b"".join(struct.pack("<3f", *n) for n in nv)
        idx = b"".join(struct.pack("<3I", *tri) for tri in t)
        lo = [min(p[k] for p in pv) for k in range(3)]
        hi = [max(p[k] for p in pv) for k in range(3)]
        a_pos = len(accessors)
        accessors.append({"bufferView": add_view(pos, 34962), "componentType": 5126, "count": len(pv),
                          "type": "VEC3", "min": lo, "max": hi})
        a_nor = len(accessors)
        accessors.append({"bufferView": add_view(nor, 34962), "componentType": 5126, "count": len(nv),
                          "type": "VEC3"})
        a_idx = len(accessors)
        accessors.append({"bufferView": add_view(idx, 34963), "componentType": 5125, "count": len(t) * 3,
                          "type": "SCALAR"})
        rgb = list(hex_rgb(colour))
        mat = {"name": f"{colour}_{hint}",
               "pbrMetallicRoughness": {"baseColorFactor": rgb + [1.0], "metallicFactor": 0.0,
                                        "roughnessFactor": 0.6}}
        if hint == "metal":
            mat["pbrMetallicRoughness"].update(metallicFactor=0.9, roughnessFactor=0.3)
        elif hint == "glass":
            mat["pbrMetallicRoughness"]["baseColorFactor"] = rgb + [0.35]
            mat["pbrMetallicRoughness"]["roughnessFactor"] = 0.05
            mat["alphaMode"] = "BLEND"
        elif hint == "emit":
            mat["emissiveFactor"] = rgb
        materials.append(mat)
        prims.append({"attributes": {"POSITION": a_pos, "NORMAL": a_nor}, "indices": a_idx,
                      "material": len(materials) - 1})

    gltf = {"asset": {"version": "2.0", "generator": "PopBlocks genserver meshing.py"},
            "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0, "name": name}],
            "meshes": [{"name": name, "primitives": prims}], "materials": materials,
            "buffers": [{"byteLength": offset}], "bufferViews": buffer_views, "accessors": accessors}
    js = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    js += b" " * ((-len(js)) % 4)
    binary = b"".join(bin_chunks)
    total = 12 + 8 + len(js) + 8 + len(binary)
    with open(path, "wb") as f:
        f.write(struct.pack("<III", 0x46546C67, 2, total))
        f.write(struct.pack("<II", len(js), 0x4E4F534A) + js)
        f.write(struct.pack("<II", len(binary), 0x004E4942) + binary)
    return path


# ----------------------------------------------------------------- OBJ writer

def write_obj(path, groups, name="object"):
    """Writes <path>.obj and a .mtl next to it. Unity imports OBJ without any package."""
    import os
    base = os.path.splitext(path)[0]
    mtl_name = os.path.basename(base) + ".mtl"
    lines = [f"# PopBlocks genserver: {name}", f"mtllib {mtl_name}", f"o {name}"]
    mtl = []
    vi = 1
    for (colour, hint), (v, t) in groups.items():
        if not t:
            continue
        mname = f"{colour.lstrip('#')}_{hint}"
        r, g, b = hex_rgb(colour)
        mtl += [f"newmtl {mname}", f"Kd {r:.4f} {g:.4f} {b:.4f}", "Ka 0 0 0",
                "Ks 0.5 0.5 0.5" if hint == "metal" else "Ks 0.05 0.05 0.05",
                "d 0.35" if hint == "glass" else "d 1", f"Ke {r:.4f} {g:.4f} {b:.4f}" if hint == "emit" else "Ke 0 0 0", ""]
        pv = [[-p[0], p[2], p[1]] for p in v]   # proper rotation of the blockstage frame
        nv = _smooth(pv, t)
        lines.append(f"usemtl {mname}")
        lines += [f"v {p[0]:.5f} {p[1]:.5f} {p[2]:.5f}" for p in pv]
        lines += [f"vn {n[0]:.4f} {n[1]:.4f} {n[2]:.4f}" for n in nv]
        lines += [f"f {a + vi}//{a + vi} {b + vi}//{b + vi} {c + vi}//{c + vi}" for a, b, c in t]
        vi += len(pv)
    with open(base + ".obj", "w", encoding="utf-8") as f:
        f.write("\n".join(lines) + "\n")
    with open(base + ".mtl", "w", encoding="utf-8") as f:
        f.write("\n".join(mtl) + "\n")
    return base + ".obj"


def shape_to_glb(obj, path):
    return write_glb(path, build(obj["parts"]), obj.get("label", "object"))


def shape_to_obj(obj, path):
    return write_obj(path, build(obj["parts"]), obj.get("label", "object"))
