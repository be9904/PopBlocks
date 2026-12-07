"""Mock generator: instant, deterministic shape programs (and GLBs) without Claude or a GPU.

Used by the "mock" and "mock_glb" modes so the Unity side can be built and tested
before the real models are set up. The objects follow blockstage/SHAPE_SPEC.md and use
every part type (box, cyl incl. cones and x/y axes, sph with scale, tor with arc and rot,
rep as dict and as grid) so the Unity builder gets a full workout. Every object has a
dark "front marker" on its -y side (the side that should face the person at row R1).
"""
import hashlib
import math

PALETTES = [
    (("cozy", "warm", "book", "책", "따뜻", "아늑"),
     ["#8b5a2b", "#d9a066", "#f2e3c6", "#a0522d", "#5c3a21", "#ffd27f", "#6b8e23"]),
    (("spooky", "forest", "dark", "haunt", "숲", "으스스", "유령"),
     ["#3b4a3b", "#4b2e5a", "#6b8f71", "#1f1f2e", "#c9a227", "#8a8a8a", "#a3ff7a"]),
    (("summer", "sea", "beach", "ocean", "여름", "바다", "해변"),
     ["#f4d58d", "#2a9d8f", "#e9c46a", "#e76f51", "#fafafa", "#3a86ff", "#ffb703"]),
]


def _hsv_hex(h, s, v):
    i = int(h * 6) % 6
    f = h * 6 - int(h * 6)
    p, q, t = v * (1 - s), v * (1 - f * s), v * (1 - (1 - f) * s)
    r, g, b = [(v, t, p), (q, v, p), (p, v, t), (p, q, v), (t, p, v), (v, p, q)][i]
    return "#%02x%02x%02x" % (int(r * 255), int(g * 255), int(b * 255))


def palette(prompt):
    low = prompt.lower()
    for keys, pal in PALETTES:
        if any(k in low for k in keys):
            return pal
    h = int(hashlib.sha1(prompt.encode("utf-8")).hexdigest()[:6], 16) / float(0xFFFFFF)
    return [_hsv_hex((h + k * 0.13) % 1.0, 0.45 + 0.08 * (k % 3), 0.55 + 0.12 * (k % 4)) for k in range(7)]


def env_colours(prompt):
    pal = palette(prompt)
    return {"floor": pal[2], "wall": pal[0]}


def _r(x):
    return round(x, 3)


def _house(c, H, P):
    w, d, h = 0.8 * c, 0.7 * c, min(0.55 * H, 1.1)
    roof = 0.5 * w / math.cos(math.radians(35))
    return "house", [
        {"t": "box", "p": [0, 0, _r(h / 2)], "s": [_r(w), _r(d), _r(h)], "c": P[1]},
        {"t": "box", "p": [0, _r(-d / 4 * 0.98), _r(h + roof * 0.25)], "s": [_r(w * 1.02), _r(d * 0.6), 0.04],
         "rot": [35, 0, 0], "c": P[3]},
        {"t": "box", "p": [0, _r(d / 4 * 0.98), _r(h + roof * 0.25)], "s": [_r(w * 1.02), _r(d * 0.6), 0.04],
         "rot": [-35, 0, 0], "c": P[3]},
        {"t": "box", "p": [0, _r(-d / 2 - 0.005), _r(h * 0.3)], "s": [_r(w * 0.25), 0.01, _r(h * 0.6)], "c": P[4]},
        {"t": "box", "p": [_r(-w * 0.3), _r(-d / 2 - 0.005), _r(h * 0.65)], "s": [0.08, 0.01, 0.08], "c": P[5],
         "m": "emit", "rep": {"n": 2, "d": [_r(w * 0.6), 0, 0]}},
        {"t": "cyl", "p": [_r(w * 0.28), _r(d * 0.15), _r(h + 0.18)], "r": 0.04, "h": 0.3, "c": P[4]},
    ]


def _tree(c, H, P):
    h = min(0.9 * H, 1.6)
    return "tree", [
        {"t": "cyl", "p": [0, 0, _r(h * 0.25)], "r": _r(0.07 * c / 0.6), "r2": _r(0.05 * c / 0.6),
         "h": _r(h * 0.5), "c": P[0]},
        {"t": "sph", "p": [0, 0, _r(h * 0.66)], "r": _r(0.32 * c), "s": [1, 1, 1.25], "c": P[6]},
        {"t": "sph", "p": [_r(0.12 * c), _r(-0.1 * c), _r(h * 0.5)], "r": _r(0.16 * c), "c": P[6]},
        {"t": "sph", "p": [0, _r(-0.31 * c), _r(h * 0.62)], "r": 0.04, "c": P[4]},
    ]


def _lamp(c, H, P):
    h = min(0.8 * H, 1.5)
    return "lamp", [
        {"t": "cyl", "p": [0, 0, 0.02], "r": _r(0.15 * c), "h": 0.04, "c": P[4], "m": "metal"},
        {"t": "cyl", "p": [0, 0, _r(h / 2)], "r": 0.02, "h": _r(h - 0.04), "c": P[4], "m": "metal"},
        {"t": "cyl", "p": [0, 0, _r(h - 0.1)], "r": _r(0.22 * c), "r2": _r(0.1 * c), "h": 0.2, "c": P[2]},
        {"t": "sph", "p": [0, 0, _r(h - 0.16)], "r": 0.05, "c": P[5], "m": "emit"},
        {"t": "box", "p": [0, _r(-0.15 * c), 0.05], "s": [0.06, 0.02, 0.02], "c": P[4]},
    ]


def _bookshelf(c, H, P):
    w, d, h = 0.84 * c, 0.4 * c, min(0.85 * H, 1.6)
    n = 4
    gap = (h - 0.04) / n
    return "bookshelf", [
        {"t": "box", "p": [_r(-w / 2 + 0.02), 0, _r(h / 2)], "s": [0.04, _r(d), _r(h)], "c": P[0],
         "rep": {"n": 2, "d": [_r(w - 0.04), 0, 0]}},
        {"t": "box", "p": [0, _r(d / 2 - 0.01), _r(h / 2)], "s": [_r(w), 0.02, _r(h)], "c": P[0]},
        {"t": "box", "p": [0, 0, 0.02], "s": [_r(w - 0.08), _r(d), 0.04], "c": P[0],
         "rep": {"n": n + 1, "d": [0, 0, _r(gap)]}},
        {"t": "box", "p": [_r(-w / 2 + 0.1), _r(-0.02), _r(0.04 + gap * 0.35)], "s": [0.04, _r(d * 0.7), _r(gap * 0.6)],
         "c": P[3], "rep": [{"n": 6, "d": [_r((w - 0.2) / 5.5), 0, 0]}, {"n": n, "d": [0, 0, _r(gap)]}]},
    ]


def _character(c, H, P):
    h = min(0.7 * H, 1.2)
    return "character", [
        {"t": "cyl", "p": [0, 0, _r(h * 0.32)], "r": _r(0.2 * c), "r2": _r(0.12 * c), "h": _r(h * 0.64), "c": P[3]},
        {"t": "sph", "p": [0, 0, _r(h * 0.64 + 0.12 * c)], "r": _r(0.14 * c), "c": P[2]},
        {"t": "tor", "p": [0, 0, _r(h * 0.4)], "R": _r(0.15 * c), "r": 0.02, "c": P[5], "m": "metal"},
        {"t": "sph", "p": [_r(-0.05 * c), _r(-0.12 * c), _r(h * 0.64 + 0.14 * c)], "r": 0.02, "c": P[4],
         "rep": {"n": 2, "d": [_r(0.1 * c), 0, 0]}},
        {"t": "cyl", "p": [0, _r(-0.15 * c), _r(h * 0.45)], "r": 0.03, "h": _r(0.12 * c), "axis": "y", "c": P[4]},
    ]


def _path(c, H, P):
    return "path", [
        {"t": "box", "p": [0, 0, 0.01], "s": [_r(0.5 * c), _r(0.98 * c), 0.02], "c": P[2]},
        {"t": "cyl", "p": [0, _r(-0.33 * c), 0.03], "r": _r(0.09 * c), "h": 0.03, "c": P[0],
         "rep": {"n": 3, "d": [0, _r(0.33 * c), 0]}},
        {"t": "box", "p": [0, _r(-0.47 * c), 0.03], "s": [_r(0.5 * c), 0.03, 0.06], "c": P[4]},
    ]


def _water(c, H, P):
    return "water", [
        {"t": "cyl", "p": [0, 0, 0.1], "r": _r(0.45 * c), "h": 0.2, "c": P[0]},
        {"t": "cyl", "p": [0, 0, 0.17], "r": _r(0.4 * c), "h": 0.08, "c": P[5] if len(P) > 5 else P[1], "m": "glass"},
        {"t": "tor", "p": [0, 0, 0.2], "R": _r(0.425 * c), "r": _r(0.025 * c), "c": P[2]},
        {"t": "cyl", "p": [0, 0, 0.35], "r": 0.03, "h": 0.3, "c": P[4], "m": "metal"},
        {"t": "box", "p": [0, _r(-0.45 * c), 0.1], "s": [0.08, 0.02, 0.08], "c": P[4]},
    ]


def _rock(c, H, P):
    return "rock", [
        {"t": "sph", "p": [0, 0, _r(0.16 * c)], "r": _r(0.36 * c), "s": [1.1, 0.9, 0.45], "c": P[0],
         "rot": [0, 0, 20]},
        {"t": "sph", "p": [_r(0.18 * c), _r(-0.12 * c), _r(0.1 * c)], "r": _r(0.14 * c), "s": [1, 1, 0.7], "c": P[4]},
        {"t": "box", "p": [0, _r(-0.3 * c), 0.03], "s": [0.06, 0.02, 0.06], "c": P[4]},
    ]


def _arch(c, H, P):
    R = 0.3 * c
    return "arch", [
        {"t": "box", "p": [_r(-R), 0, _r(H * 0.2)], "s": [0.06, 0.12, _r(H * 0.4)], "c": P[0],
         "rep": {"n": 2, "d": [_r(2 * R), 0, 0]}},
        {"t": "tor", "p": [0, 0, _r(H * 0.4)], "R": _r(R), "r": 0.04, "arc": 180, "rot": [90, 0, 0], "c": P[3]},
        {"t": "sph", "p": [0, 0, _r(H * 0.4 + R + 0.04 + 0.05)], "r": 0.05, "c": P[5], "m": "emit"},
        {"t": "box", "p": [0, _r(-0.08), 0.02], "s": [_r(2 * R), 0.04, 0.04], "c": P[4]},
    ]


TEMPLATES = [
    (("house", "home", "집", "hut", "shop", "booth"), _house),
    (("tree", "나무", "plant", "bush"), _tree),
    (("lamp", "light", "조명", "가로등", "lantern"), _lamp),
    (("shelf", "book", "책장", "cabinet"), _bookshelf),
    (("character", "person", "캐릭터", "사람", "figure", "npc"), _character),
    (("path", "road", "길", "floor", "carpet"), _path),
    (("water", "pond", "fountain", "물", "연못", "pool"), _water),
    (("rock", "stone", "바위", "돌"), _rock),
]


def mock_object(type_id, role, prompt, cell, max_h):
    """One mock object for a block type: {"label", "prompt", "parts"} (blockstage format)."""
    P = palette(prompt)
    low = (role or "").lower()
    fn = next((f for keys, f in TEMPLATES if any(k in low for k in keys)), None)
    if fn is None:  # no role: pick a template from the type id so different types differ
        h = int(hashlib.sha1(type_id.encode("utf-8")).hexdigest()[:4], 16)
        fn = [_arch, _house, _tree, _lamp, _bookshelf, _character, _water, _rock][h % 8]
    label, parts = fn(float(cell), float(max_h), P)
    words = prompt.strip() or "default"
    return {"label": f"{label} ({words})", "prompt": f"mock {label} in the style '{words}'", "parts": parts}


def mock_glb(obj, path):
    """Write a GLB of a mock object, normalised like a TRELLIS output (centred, fits a unit cube)."""
    import meshing
    groups = meshing.build(obj["parts"])
    lo, hi = meshing.bounds(groups)
    centre = [(lo[k] + hi[k]) / 2 for k in range(3)]
    size = max(hi[k] - lo[k] for k in range(3)) or 1.0
    norm = {}
    for key, (v, t) in groups.items():
        norm[key] = ([[(p[k] - centre[k]) / size for k in range(3)] for p in v], t)
    return meshing.write_glb(path, norm, obj.get("label", "object"))
