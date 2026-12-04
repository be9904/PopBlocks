"""Shape-program helpers shared by render.py and gen.py (no Blender dependency)."""
import itertools
import json
import math

TYPES = {"box", "cyl", "sph", "tor"}


def expand(parts):
    """Resolve `rep` into individual parts."""
    out = []
    for part in parts:
        reps = part.get("rep")
        if not reps:
            out.append(part)
            continue
        if isinstance(reps, dict):
            reps = [reps]
        ranges = [range(max(int(r.get("n", 1)), 0)) for r in reps]
        for idx in itertools.product(*ranges):
            q = {k: v for k, v in part.items() if k != "rep"}
            p = list(part["p"])
            for i, r in zip(idx, reps):
                p = [p[k] + i * r["d"][k] for k in range(3)]
            q["p"] = p
            out.append(q)
    return out


def rot_matrix(rot_deg):
    """3x3 matrix for Euler degrees applied X, then Y, then Z (R = Rz·Ry·Rx)."""
    rx, ry, rz = (math.radians(v) for v in rot_deg)
    cx, sx, cy, sy, cz, sz = math.cos(rx), math.sin(rx), math.cos(ry), math.sin(ry), math.cos(rz), math.sin(rz)
    return [[cz * cy, cz * sy * sx - sz * cx, cz * sy * cx + sz * sx],
            [sz * cy, sz * sy * sx + cz * cx, sz * sy * cx - cz * sx],
            [-sy, cy * sx, cy * cx]]


def _half_extent(part):
    """Axis-aligned half extent of a part's (rotated) bounding box."""
    t = part["t"]
    if t == "box":
        he = [v / 2 for v in part["s"]]
    elif t == "cyl":
        r = max(part["r"], part.get("r2", part["r"]))
        ax = "xyz".index(part.get("axis", "z"))
        he = [r, r, r]
        he[ax] = part["h"] / 2
    elif t == "sph":
        s = part.get("s", [1, 1, 1])
        he = [part["r"] * v for v in s]
    else:  # tor
        o = part["R"] + part["r"]
        he = [o, o, part["r"]]
    if part.get("rot") and any(part["rot"]):
        R = rot_matrix(part["rot"])
        he = [sum(abs(R[i][k]) * he[k] for k in range(3)) for i in range(3)]
    return he


def validate(parts, size, tol=0.06):
    """Return a list of problems (empty = ok)."""
    problems = []
    if not isinstance(parts, list) or not parts:
        return ["parts must be a non-empty list"]
    w, d, h = size
    lo = [-w / 2 - tol, -d / 2 - tol, -tol]
    hi = [w / 2 + tol, d / 2 + tol, h + tol]
    try:
        flat = expand(parts)
    except Exception as e:  # malformed rep / p
        return [f"cannot expand parts: {e}"]
    for i, part in enumerate(flat):
        t = part.get("t")
        if t not in TYPES:
            problems.append(f"part {i}: unknown type {t!r}")
            continue
        try:
            he = _half_extent(part)
            p = part["p"]
            for k in range(3):
                if p[k] - he[k] < lo[k] or p[k] + he[k] > hi[k]:
                    problems.append(
                        f"part {i} ({t}) leaves the block on {'xyz'[k]}: "
                        f"[{p[k]-he[k]:.2f},{p[k]+he[k]:.2f}] vs [{lo[k]+tol:.2f},{hi[k]-tol:.2f}]")
                    break
        except Exception as e:
            problems.append(f"part {i} ({t}): bad fields ({e})")
    return problems


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def load_scene(path):
    """Load a layout and resolve each block's `size` (the physical block) and
    `bounds` (the box its generated object may occupy: block footprint x max height)."""
    scene = load(path)
    for b in scene["blocks"]:
        if "size" not in b:
            b["size"] = list(scene["block_types"][b["type"]]["size"])
        b["bounds"] = [b["size"][0], b["size"][1], scene.get("max_object_height", b["size"][2])]
    return scene


if __name__ == "__main__":
    import sys
    scene = load_scene(sys.argv[1])
    concept = load(sys.argv[2])
    sizes = {b["id"]: b["bounds"] for b in scene["blocks"]}
    bad = 0
    for bid, obj in concept["objects"].items():
        probs = validate(obj["parts"], sizes[bid])
        n = len(expand(obj["parts"]))
        print(f"{bid} {obj.get('label','')}: {n} parts, {'OK' if not probs else probs}")
        bad += bool(probs)
    sys.exit(1 if bad else 0)
