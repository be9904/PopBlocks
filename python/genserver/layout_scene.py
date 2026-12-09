"""Board layout -> FLUX.2 klein scene -> one object photo per block type (the input for TRELLIS image->3D).

Steps (genserver.py runs this for the "layout" mode):
  1) Draw the board as simple primitives: a gray board, the two room walls right behind column C1 and row R6
     (beige), and one coloured marker per placed block: a flat square on the floor ("flat", default) or a cube
     ("cube"). All markers are the same size, like the real blocks; only the colour tells the block type.
     Fixed camera from the entrance (R1 side).
  2) FLUX.2 klein turns that picture into a photo of the space in the prompt's style: same camera, the markers
     removed, and one real object standing on the floor where each marker was, in its natural size (the prompt
     names what each colour marks).
  3) For every block type, the space of one of its blocks (its cell, up to the object's planned height) is projected
     into the photo, that part is cut out, and
     FLUX.2 klein redraws that object alone on a white background (a product photo, for TRELLIS).
     A type that is not on the board gets an object drawn in the style of the whole photo.
  4) The floor and wall colours of the photo (median of many points on empty floor cells and on the walls) go back
     to genserver as "env" {"floor": "#rrggbb", "wall": "#rrggbb"}; Unity paints its room with them.

Run with the Python that has torch + diffusers (the one blockstage/models/setup_trellis.sh installed into):
  CUDA_VISIBLE_DEVICES=0 python3 layout_scene.py --job job.json
  python3 layout_scene.py --demo [--out DIR]          # no GPU: draws an example layout and the crop boxes only
  CUDA_VISIBLE_DEVICES=0 python3 layout_scene.py --compare --prompt "cozy book cafe" [--job job.json] [--out DIR]
      # scene photo with each marker style (flat, cube) side by side in DIR/compare.png, to pick the better one

Pictures go to out_dir (genserver: out/runs/<prompt>__<layout>/), all named after the message id ("prefix"), so they pile up in order:
  <id>_layout.png   the board drawing given to FLUX      <id>_scene.png         the FLUX photo of the space
  <id>_crop_<type>.png  the part cut out for each type   <id>_object_<type>.png the object picture given to TRELLIS
  <id>_info.json    prompt, blocks, colours and the prompts used

job.json:
  {"prompt": "cozy coffee shop", "scene_description": "...", "seed": 0,
   "rows": 6, "cols": 4, "cell": 1.5, "max_height": 2.8,
   "out_dir": "...", "prefix": "<file name prefix>", "width": 1280, "height": 768,
   "blocks": [{"row": 0, "col": 0, "id": "R6k8"}, ...],
   "types":  [{"id": "R6k8", "label": "wooden counter", "prompt": "...", "height_m": 1.0,
               "out": ".../<key>.png", "preview": ".../<key>.jpg"},
              {"id": "R15k", "label": "plant", "height_m": 1.3, "skip": true}, ...]}
  ("skip": the type is drawn as a box and named in the scene prompt, but no object picture is made for it)

One JSON line per step on stdout (everything else goes to stderr):
  {"step": "layout", "ok": true, "out": ".../<prefix>_layout.png"}
  {"step": "scene",  "ok": true, "out": ".../<prefix>_scene.png"}
  {"step": "object", "id": "R6k8", "ok": true, "out": ..., "preview": ..., "crop": ..., "cell": "R1C1", "bbox": [x0, y0, x1, y1]}
"""
import argparse
import json
import math
import os
import sys
import time

from PIL import Image, ImageDraw

# One colour per block type (the firmware ids), so the same type always has the same colour.
TYPE_COLOURS = {
    "R6k8": ("red", (214, 48, 49)),
    "R15k": ("green", (46, 160, 67)),
    "R3k3": ("yellow", (242, 201, 46)),
    "R4k7": ("blue", (45, 98, 214)),
    "R10k": ("purple", (142, 68, 196)),
    "R22k": ("orange", (240, 133, 34)),
    "R47k": ("cyan", (32, 182, 199)),
    "R100k": ("pink", (232, 98, 170)),
}
EXTRA_COLOURS = [("brown", (140, 90, 50)), ("lime", (150, 205, 50)), ("navy", (30, 45, 120)), ("magenta", (200, 40, 160)),
                 ("teal", (20, 128, 128)), ("black", (35, 35, 35))]
BACKGROUND = (226, 226, 230)
BOARD = (150, 150, 155)
BOARD_EDGE = (118, 118, 124)
WALL = (218, 202, 176)          # the room walls behind C1 and R6 (beige, unlike any block colour)
WALL_HEIGHT = 3.0               # metres (PopBlocksRoom's ceiling height)
BLOCK_FOOTPRINT = 0.72   # marker width and depth, share of a cell (all blocks the same)
# How a block is drawn. FLUX.2 klein keeps the shapes of its input picture, so a coloured cube tends to stay a
# cube (a plinth with a small object on top). "flat" draws a thin coloured square on the floor instead, which
# only marks the spot. "cube" is the earlier drawing (box height = share of a cell).
MARKERS = {"flat": {"height_m": 0.03, "noun": "square"}, "cube": {"height_share": 0.72, "noun": "cube"}}
DEFAULT_MARKER = "flat"

SCENE_PROMPT = (
    "Turn this simple colour-coded 3D layout into a photorealistic interior photograph of {concept}. {description} "
    "Keep exactly the same camera angle, the same floor area and the same two walls (the left wall and the back wall). "
    "Give the walls a finish and colour that suit the style, and make the gray board a real floor that suits the style. "
    "Each coloured {noun} marks the spot of one piece of furniture or object. {replace} "
    "The arrangement of the room, seen from the entrance: {arrangement}. "
    "Every object must look like the real thing, in its natural real-world size and shape, with realistic materials, "
    "textures, details and lighting that suit the style. {leftover} No people or human figures, no text.")
MARKER_TEXT = {   # (how to replace, what must not be left)
    "flat": ("Replace every coloured square with its object, standing directly on the floor exactly where the square is.",
             "No coloured squares, rugs, mats, cubes, plinths or pedestals left."),
    "cube": ("Replace every coloured cube with its object, standing directly on the floor exactly where the cube is; "
             "the cube itself disappears and nothing stands on top of it.",
             "No coloured cubes, blocks, plinths, pedestals or display stands left."),
}


def marker_of(job):
    m = job.get("marker") or DEFAULT_MARKER
    return m if m in MARKERS else DEFAULT_MARKER


def scene_prompt(job, boxes, types):
    m = marker_of(job)
    replace, leftover = MARKER_TEXT[m]
    text = SCENE_PROMPT.format(concept=job.get("prompt", ""), description=job.get("scene_description", ""),
                               noun=MARKERS[m]["noun"], replace=replace, leftover=leftover,
                               arrangement=arrangement_text(boxes, types, MARKERS[m]["noun"],
                                                            int(job["rows"]), int(job["cols"])))
    return " ".join(text.split())
OBJECT_PROMPT = (
    "Product photo of the {label} in the centre of the reference photo: the same object with the same shape, "
    "materials and colours, shown alone and whole, three-quarter front view from slightly above, on a plain white "
    "background, soft even studio lighting, no floor, no other objects, no people or human figures, no text. {detail}")
OBJECT_FROM_SCENE_PROMPT = (
    "Product photo of a {label} that belongs in the reference photo: the same style, materials and colours as the "
    "room in the photo, shown alone and whole, three-quarter front view from slightly above, on a plain white "
    "background, soft even studio lighting, no floor, no other objects, no people or human figures, no text. {detail}")


def emit(rec):
    sys.__stdout__.write(json.dumps(rec, ensure_ascii=False) + "\n")
    sys.__stdout__.flush()


def cell_name(r, c):
    return f"R{r + 1}C{c + 1}"


# ---------------------------------------------------------------------------- tiny 3D camera

def sub(a, b): return (a[0] - b[0], a[1] - b[1], a[2] - b[2])
def dot(a, b): return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]
def cross(a, b): return (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])


def norm(a):
    n = math.sqrt(dot(a, a)) or 1.0
    return (a[0] / n, a[1] / n, a[2] / n)


class Camera:
    """Pinhole camera. World: x = C1 -> C4 (right), y = up, z = R1 -> R6 (away from the entrance)."""

    def __init__(self, eye, target, fov_y_deg, width, height):
        self.eye, self.w, self.h = eye, width, height
        self.fwd = norm(sub(target, eye))
        self.right = norm(cross((0.0, 1.0, 0.0), self.fwd))
        self.up = cross(self.fwd, self.right)
        self.f = (height / 2) / math.tan(math.radians(fov_y_deg) / 2)

    def project(self, p):
        d = sub(p, self.eye)
        z = dot(d, self.fwd)
        z = max(z, 1e-3)
        return (self.w / 2 + self.f * dot(d, self.right) / z, self.h / 2 - self.f * dot(d, self.up) / z, z)


def fit_camera(width, height, board_w, board_d, top, fov=50.0, pitch=48.0, margin=0.05):
    """Camera at the entrance (in front of R1), looking down at the board centre, moved back until all fits."""
    target = (board_w / 2, 0.0, board_d / 2)
    back = (0.0, math.sin(math.radians(pitch)), -math.cos(math.radians(pitch)))
    pts = [(x, y, z) for x in (0.0, board_w) for z in (0.0, board_d) for y in (0.0, top)]
    dist = max(board_w, board_d) * 0.5
    for _ in range(200):
        eye = (target[0] + back[0] * dist, back[1] * dist, target[2] + back[2] * dist)
        cam = Camera(eye, target, fov, width, height)
        ok = True
        for p in pts:
            u, v, _ = cam.project(p)
            if not (margin * width <= u <= (1 - margin) * width and margin * height <= v <= (1 - margin) * height):
                ok = False
                break
        if ok:
            return cam
        dist *= 1.05
    return cam


# ---------------------------------------------------------------------------- layout picture

def colour_of(type_id, extra_used):
    if type_id in TYPE_COLOURS:
        return TYPE_COLOURS[type_id]
    if type_id not in extra_used:
        extra_used[type_id] = EXTRA_COLOURS[len(extra_used) % len(EXTRA_COLOURS)]
    return extra_used[type_id]


def shade(rgb, k):
    return tuple(max(0, min(255, int(c * k))) for c in rgb)


def box_faces(x0, x1, y0, y1, z0, z1):
    """(normal, corners) for the 5 visible-able faces of a box (no bottom)."""
    return [
        ((0, 1, 0), [(x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1)]),   # top
        ((0, 0, -1), [(x0, y0, z0), (x1, y0, z0), (x1, y1, z0), (x0, y1, z0)]),  # front (towards R1)
        ((0, 0, 1), [(x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1)]),   # back
        ((-1, 0, 0), [(x0, y0, z0), (x0, y0, z1), (x0, y1, z1), (x0, y1, z0)]),  # left
        ((1, 0, 0), [(x1, y0, z0), (x1, y0, z1), (x1, y1, z1), (x1, y1, z0)]),   # right
    ]


FACE_LIGHT = {(0, 1, 0): 1.0, (0, 0, -1): 0.82, (0, 0, 1): 0.6, (-1, 0, 0): 0.68, (1, 0, 0): 0.72}


def render_layout(job, ss=2):
    """
    Returns (image, boxes, samples). boxes: one dict per placed block with its id, cell, colour and 2D bbox in pixels.
    samples: {"floor": [(u, v), ...], "wall": [...]}: pixels on empty floor cells and on the walls, away from
    every block's space, where the floor and wall colours of the generated photo are measured.
    """
    W, H = int(job.get("width", 1280)), int(job.get("height", 768))
    rows, cols, cell = int(job["rows"]), int(job["cols"]), float(job["cell"])
    max_h = float(job.get("max_height", 2.8))
    # planned real heights: not drawn (every box is the same), only used for the room above each box when cropping
    heights = {t["id"]: max(0.1, min(float(t.get("height_m") or 1.0), max_h)) for t in job.get("types", [])}
    s = cell * BLOCK_FOOTPRINT                    # every block: the same marker, like the real blocks
    mk = MARKERS[marker_of(job)]
    box_h = mk["height_m"] if "height_m" in mk else cell * mk["height_share"]
    bw, bd = cols * cell, rows * cell
    top = max([heights.get(b["id"], 1.0) for b in job.get("blocks", [])] + [box_h])
    cam = fit_camera(W * ss, H * ss, bw, bd, top)

    img = Image.new("RGB", (W * ss, H * ss), BACKGROUND)
    dr = ImageDraw.Draw(img)

    def poly(points, fill, outline=None, width=0):
        pts = [cam.project(p)[:2] for p in points]
        dr.polygon(pts, fill=fill, outline=outline, width=width)

    # the room walls right behind C1 (x = 0) and R6 (z = depth): only their inner faces show
    wall_h = float(job.get("wall_height", WALL_HEIGHT))
    poly([(0.0, 0.0, 0.0), (0.0, wall_h, 0.0), (0.0, wall_h, bd), (0.0, 0.0, bd)], shade(WALL, 0.9))
    poly([(0.0, 0.0, bd), (0.0, wall_h, bd), (bw, wall_h, bd), (bw, 0.0, bd)], WALL)
    dr.line([cam.project(p)[:2] for p in ((0.0, 0.0, bd), (0.0, wall_h, bd))], fill=shade(WALL, 0.7), width=ss)

    # the board: a thin slab
    t = 0.06
    for normal, quad in box_faces(0, bw, -t, 0, 0, bd):
        centre = tuple(sum(c[i] for c in quad) / 4 for i in range(3))
        if dot(normal, sub(cam.eye, centre)) > 0:
            poly(quad, BOARD if normal == (0, 1, 0) else BOARD_EDGE)

    # the blocks: far to near (painter's algorithm)
    extra_used = {}
    boxes = []
    for b in job.get("blocks", []):
        r, c = int(b["row"]), int(b["col"])
        cx, cz = (c + 0.5) * cell, (r + 0.5) * cell
        h = box_h
        name, rgb = colour_of(b["id"], extra_used)
        x0, x1, z0, z1 = cx - s / 2, cx + s / 2, cz - s / 2, cz + s / 2

        def bbox_of(hx, hz, hy):
            uv = [cam.project((x, y, z)) for x in (cx - hx, cx + hx) for y in (0.0, hy) for z in (cz - hz, cz + hz)]
            return [min(p[0] for p in uv) / ss, min(p[1] for p in uv) / ss,
                    max(p[0] for p in uv) / ss, max(p[1] for p in uv) / ss]
        box = bbox_of(s / 2, s / 2, h)
        # where the real object may be in the photo: its cell, up to its planned height (at least the box)
        room = bbox_of(cell * 0.5, cell * 0.5, max(h, heights.get(b["id"], 1.0)))
        dist = math.dist(cam.eye, (cx, h / 2, cz))
        boxes.append({"id": b["id"], "row": r, "col": c, "cell": cell_name(r, c), "colour": name, "rgb": rgb,
                      "geom": (x0, x1, 0.0, h, z0, z1), "dist": dist, "bbox": box,
                      "reach": [min(box[0], room[0]), min(box[1], room[1]), max(box[2], room[2]), max(box[3], room[3])]})
    for bx in sorted(boxes, key=lambda q: -q["dist"]):
        x0, x1, y0, y1, z0, z1 = bx["geom"]
        faces = []
        for normal, quad in box_faces(x0, x1, y0, y1, z0, z1):
            centre = tuple(sum(c[i] for c in quad) / 4 for i in range(3))
            if dot(normal, sub(cam.eye, centre)) > 0:
                faces.append((normal, quad))
        for normal, quad in faces:
            poly(quad, shade(bx["rgb"], FACE_LIGHT[normal]), outline=shade(bx["rgb"], 0.45), width=ss)
    img = img.resize((W, H), Image.LANCZOS)
    for bx in boxes:
        del bx["geom"]

    # where to measure the floor and wall colours of the photo later
    def free(p):
        u, v, _ = cam.project(p)
        u, v = u / ss, v / ss
        if not (2 <= u < W - 2 and 2 <= v < H - 2):
            return None
        for bx in boxes:
            x0, y0, x1, y1 = bx["reach"]
            if x0 <= u <= x1 and y0 <= v <= y1:
                return None
        return (u, v)
    taken = {(int(b["row"]), int(b["col"])) for b in job.get("blocks", [])}
    grid = (0.2, 0.35, 0.5, 0.65, 0.8)
    floor = [free(((c + fx) * cell, 0.0, (r + fz) * cell))
             for r in range(rows) for c in range(cols) if (r, c) not in taken for fx in grid for fz in grid]
    heights_on_wall = [wall_h * k for k in (0.2, 0.35, 0.5, 0.65, 0.8)]
    wall = ([free((0.0, y, bd * k)) for k in (0.1, 0.25, 0.4, 0.55, 0.7, 0.85, 0.97) for y in heights_on_wall] +
            [free((bw * k, y, bd)) for k in (0.03, 0.15, 0.3, 0.45, 0.6, 0.75, 0.9) for y in heights_on_wall])
    samples = {"floor": [p for p in floor if p], "wall": [p for p in wall if p]}
    return img, boxes, samples


def measure_colours(photo, samples, min_points=6):
    """Median colour of the photo around each sample point -> {"floor": "#rrggbb", "wall": "#rrggbb"} (what was measurable)."""
    px = photo.convert("RGB").load()
    W, H = photo.size
    out = {}
    for name, points in samples.items():
        cols = []
        for u, v in points:
            u, v = int(u), int(v)
            near = [px[x, y] for x in range(max(0, u - 2), min(W, u + 3)) for y in range(max(0, v - 2), min(H, v + 3))]
            cols.append(tuple(sum(c[i] for c in near) / len(near) for i in range(3)))
        if len(cols) < min_points:
            continue
        med = [sorted(c[i] for c in cols)[len(cols) // 2] for i in range(3)]
        out[name] = "#%02x%02x%02x" % tuple(int(round(x)) for x in med)
    return out


def occlusion(box, boxes):
    """Share of this box's 2D area covered by boxes nearer to the camera (rough, bbox based)."""
    x0, y0, x1, y1 = box["bbox"]
    area = max(1.0, (x1 - x0) * (y1 - y0))
    covered = 0.0
    for o in boxes:
        if o is box or o["dist"] >= box["dist"]:
            continue
        ox0, oy0, ox1, oy1 = o["bbox"]
        w, h = min(x1, ox1) - max(x0, ox0), min(y1, oy1) - max(y0, oy0)
        if w > 0 and h > 0:
            covered += w * h
    return min(1.0, covered / area)


def pick_boxes(boxes):
    """One block per type: the least hidden one (then the biggest on screen)."""
    best = {}
    for b in boxes:
        score = (occlusion(b, boxes), -((b["bbox"][2] - b["bbox"][0]) * (b["bbox"][3] - b["bbox"][1])))
        if b["id"] not in best or score < best[b["id"]][0]:
            best[b["id"]] = (score, b)
    return {tid: v[1] for tid, v in best.items()}


def crop_rect(bbox, W, H, pad=0.15, min_size=192):
    """Square crop around a block's space (its "reach", with some room around it), kept inside the picture."""
    x0, y0, x1, y1 = bbox
    side = max(x1 - x0, y1 - y0) * (1 + 2 * pad)
    side = min(max(side, min_size), W, H)
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    left = min(max(cx - side / 2, 0), W - side)
    top = min(max(cy - side / 2, 0), H - side)
    return [int(left), int(top), int(left + side), int(top + side)]


def place_words(row, col, rows, cols):
    """Where a cell is, seen from the entrance (row 0 = R1, nearest; col 0 = C1, left, by the left wall;
    the last row is by the back wall): 'at the front, left of centre', 'in the middle, right', 'in the back left corner'"""
    depth = ["at the front", "in the middle", "at the back"][min(2, int(3 * (row + 0.5) / rows))]
    f = (col + 0.5) / cols
    side = "left" if f < 0.3 else "left of centre" if f < 0.5 else "right of centre" if f < 0.7 else "right"
    if row == rows - 1 and col == 0:
        return "in the back left corner, against the left wall and the back wall"
    text = f"{depth}, {side}"
    if col == 0:
        text += ", against the left wall"
    if row == rows - 1:
        text += ", against the back wall"
    return text


def arrangement_text(boxes, types, noun, rows, cols):
    """'the red square at the front, left, against the left wall becomes a counter (about 1.0 m tall); ...'
    One entry per block, from the back of the room to the front, left to right."""
    labels = {t["id"]: (t.get("label") or t["id"]) for t in types}
    heights = {t["id"]: t.get("height_m") for t in types}
    parts = []
    for b in sorted(boxes, key=lambda q: (-int(q["row"]), int(q["col"]))):
        label = labels.get(b["id"], b["id"])
        size = f" (about {float(heights[b['id']]):.1f} m tall)" if heights.get(b["id"]) else ""
        article = "an" if label[:1].lower() in "aeiou" else "a"
        parts.append(f"the {b['colour']} {noun} {place_words(int(b['row']), int(b['col']), rows, cols)} "
                     f"becomes {article} {label}{size}")
    return "; ".join(parts) if parts else f"there are no {noun}s, so keep the floor free"


def save(img, path, preview=None):
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    img.save(path)
    if preview:
        small = img.convert("RGB")
        small.thumbnail((768, 768))
        small.save(preview, quality=85)


# ---------------------------------------------------------------------------- main

def run(job, steps=4, render_only=False):
    out_dir, prefix = job["out_dir"], job.get("prefix", "layout")
    W, H = int(job.get("width", 1280)), int(job.get("height", 768))
    seed = int(job.get("seed", 0))
    types = job.get("types", [])

    layout, boxes, samples = render_layout(job)
    lp = os.path.join(out_dir, prefix + "_layout.png")
    save(layout, lp)
    picked = pick_boxes(boxes)
    info = {"message_id": prefix, "prompt": job.get("prompt", ""), "time": time.strftime("%Y-%m-%d %H:%M:%S"),
            "rows": job.get("rows"), "cols": job.get("cols"), "cell": job.get("cell"),
            "boxes": [{k: b[k] for k in ("id", "cell", "colour", "bbox")} for b in boxes], "objects": {}}
    info_path = os.path.join(out_dir, prefix + "_info.json")

    def write_info():
        with open(info_path, "w", encoding="utf-8") as f:
            json.dump(info, f, ensure_ascii=False, indent=1)
    write_info()
    emit({"step": "layout", "ok": True, "out": lp, "boxes": info["boxes"]})
    if render_only:
        dr = ImageDraw.Draw(layout)
        for tid, b in picked.items():
            dr.rectangle(crop_rect(b.get("reach") or b["bbox"], W, H), outline=(0, 0, 0), width=3)
            dr.text((b["bbox"][0], b["bbox"][1] - 14), f"{tid} {b['cell']}", fill=(0, 0, 0))
        for name, dot_colour in (("floor", (0, 160, 0)), ("wall", (0, 60, 220))):   # where the colours are measured
            for u, v in samples[name]:
                dr.ellipse([u - 2, v - 2, u + 2, v + 2], fill=dot_colour)
        save(layout, os.path.join(out_dir, prefix + "_crops.png"))
        return 0

    t0 = time.time()
    try:
        import torch
        from diffusers import Flux2KleinPipeline
        pipe = Flux2KleinPipeline.from_pretrained("black-forest-labs/FLUX.2-klein-4B", torch_dtype=torch.bfloat16).to("cuda")
    except Exception as e:  # tell genserver why (out of GPU memory, missing package, no model files ...)
        import traceback
        traceback.print_exc()
        emit({"step": "scene", "ok": False, "error": f"FLUX could not start: {type(e).__name__}: {str(e)[:300]}"})
        return 1
    load_s = round(time.time() - t0, 1)
    print(f"FLUX loaded in {load_s} s", file=sys.stderr)

    def draw(prompt, image, w, h, s):
        g = torch.Generator("cuda").manual_seed(s)
        return pipe(prompt=prompt, image=image, height=h, width=w, guidance_scale=1.0,
                    num_inference_steps=steps, generator=g).images[0]

    # 2) the scene photo, same camera as the layout
    prompt = scene_prompt(job, boxes, types)
    sp = os.path.join(out_dir, prefix + "_scene.png")
    info["scene_prompt"] = prompt
    try:
        t = time.time()
        scene = draw(prompt, layout, W, H, seed)
        if scene.size != (W, H):
            scene = scene.resize((W, H), Image.LANCZOS)
        save(scene, sp)
        env = measure_colours(scene, samples)     # floor and wall colours for Unity's room
        info["env"] = env
        write_info()
        emit({"step": "scene", "ok": True, "out": sp, "prompt": prompt, "gen_s": round(time.time() - t, 2), "env": env,
              "load_s": load_s})
    except Exception as e:  # without a scene there is nothing to cut objects from
        emit({"step": "scene", "ok": False, "error": f"{type(e).__name__}: {e}"})
        return 1

    # 3) one product photo per block type, cut from the scene
    failed = 0
    for i, t_ in enumerate(types):
        if t_.get("skip"):      # already made earlier (cache): only its box is drawn
            continue
        tid = t_["id"]
        label = t_.get("label") or tid
        detail = (t_.get("prompt") or "").strip()
        rec = {"step": "object", "id": tid, "index": i, "ok": False, "out": t_["out"]}
        try:
            b = picked.get(tid)
            if b is not None:
                rect = crop_rect(b.get("reach") or b["bbox"], W, H)
                ref = scene.crop(rect)
                cp = os.path.join(out_dir, f"{prefix}_crop_{tid}.png")
                save(ref, cp)
                rec.update(crop=cp, cell=b["cell"], bbox=rect)
                text = OBJECT_PROMPT.format(label=label, detail=detail)
            else:
                ref = scene
                text = OBJECT_FROM_SCENE_PROMPT.format(label=label, detail=detail)
            t = time.time()
            obj = draw(text, ref, 1024, 1024, seed + 1 + i)
            save(obj, t_["out"])                                                  # TRELLIS input (genserver cache)
            save(obj, os.path.join(out_dir, f"{prefix}_object_{tid}.png"))        # kept with the other pictures
            rec.update(ok=True, prompt=text, gen_s=round(time.time() - t, 2))
            info["objects"][tid] = {"label": label, "cell": rec.get("cell"), "prompt": text}
            write_info()
        except Exception as e:
            rec["error"] = f"{type(e).__name__}: {e}"
            failed += 1
        emit(rec)
    wanted = [t_ for t_ in types if not t_.get("skip")]
    return 1 if wanted and failed == len(wanted) else 0


DEMO = {"prompt": "cozy coffee shop", "rows": 6, "cols": 4, "cell": 1.5, "max_height": 2.8, "prefix": "demo",
        "blocks": [{"row": 0, "col": 0, "id": "R6k8"}, {"row": 0, "col": 1, "id": "R6k8"}, {"row": 1, "col": 3, "id": "R15k"},
                   {"row": 2, "col": 1, "id": "R22k"}, {"row": 2, "col": 2, "id": "R47k"}, {"row": 3, "col": 0, "id": "R3k3"},
                   {"row": 4, "col": 2, "id": "R10k"}, {"row": 5, "col": 0, "id": "R4k7"}, {"row": 5, "col": 3, "id": "R100k"}],
        "types": [{"id": "R6k8", "label": "counter", "height_m": 1.0}, {"id": "R15k", "label": "potted plant", "height_m": 1.3},
                  {"id": "R3k3", "label": "floor lamp", "height_m": 1.6}, {"id": "R4k7", "label": "shelf", "height_m": 1.8},
                  {"id": "R10k", "label": "display figure", "height_m": 1.6}, {"id": "R22k", "label": "display table", "height_m": 0.8},
                  {"id": "R47k", "label": "armchair", "height_m": 0.85}, {"id": "R100k", "label": "photo spot backdrop", "height_m": 2.0}]}


def compare(job, out_dir, steps=4, seeds=(0, 1)):
    """Scene photo for each marker style and seed, in one picture (top row: layouts, then one row per seed)."""
    import torch
    from diffusers import Flux2KleinPipeline
    from PIL import ImageDraw as _D
    t0 = time.time()
    pipe = Flux2KleinPipeline.from_pretrained("black-forest-labs/FLUX.2-klein-4B", torch_dtype=torch.bfloat16).to("cuda")
    print(f"FLUX loaded in {time.time() - t0:.1f} s", file=sys.stderr)
    W, H = int(job.get("width", 1280)), int(job.get("height", 768))
    os.makedirs(out_dir, exist_ok=True)
    columns = []
    for m in MARKERS:
        jm = dict(job, marker=m)
        layout, boxes, _ = render_layout(jm)
        prompt = scene_prompt(jm, boxes, jm.get("types", []))
        col = [(f"{m}: layout", layout)]
        for sd in seeds:
            g = torch.Generator("cuda").manual_seed(sd)
            img = pipe(prompt=prompt, image=layout, height=H, width=W, guidance_scale=1.0,
                       num_inference_steps=steps, generator=g).images[0].resize((W, H))
            img.save(os.path.join(out_dir, f"compare_{m}_seed{sd}.png"))
            col.append((f"{m}: seed {sd}", img))
        with open(os.path.join(out_dir, f"compare_{m}_prompt.txt"), "w", encoding="utf-8") as f:
            f.write(prompt + "\n")
        columns.append(col)
    tw, th = W // 2, H // 2
    sheet = Image.new("RGB", (tw * len(columns), th * len(columns[0])), (255, 255, 255))
    for ci, col in enumerate(columns):
        for ri, (label, img) in enumerate(col):
            sheet.paste(img.resize((tw, th)), (ci * tw, ri * th))
            d = _D.Draw(sheet)
            d.rectangle([ci * tw, ri * th, ci * tw + 170, ri * th + 22], fill=(0, 0, 0))
            d.text((ci * tw + 6, ri * th + 5), label, fill=(255, 255, 255))
    path = os.path.join(out_dir, "compare.png")
    sheet.save(path)
    print("compare sheet: " + path, file=sys.stderr)
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--job", help="job JSON (see the top of this file)")
    ap.add_argument("--steps", type=int, default=4)
    ap.add_argument("--render-only", action="store_true", help="draw the layout and the crop boxes only (no GPU)")
    ap.add_argument("--demo", action="store_true", help="example board, layout only (no GPU)")
    ap.add_argument("--out", default="out_layout_demo", help="folder for --demo and --compare")
    ap.add_argument("--marker", choices=sorted(MARKERS), help="how blocks are drawn (default: the job's, else flat)")
    ap.add_argument("--compare", action="store_true", help="GPU: scene photo with each marker style, side by side")
    ap.add_argument("--prompt", help="--compare / --demo: the concept text")
    a = ap.parse_args()

    # keep stdout for the JSON lines only
    sys.stdout = sys.stderr
    if a.demo or (a.compare and not a.job):
        job = dict(DEMO, out_dir=a.out, types=[dict(t, out=os.path.join(a.out, f"demo_{t['id']}.png")) for t in DEMO["types"]])
    elif a.job:
        with open(a.job, encoding="utf-8") as f:
            job = json.load(f)
    else:
        ap.error("--job, --demo or --compare is needed")
    if a.prompt:
        job["prompt"] = a.prompt
    if a.marker:
        job["marker"] = a.marker
    if a.demo:
        sys.exit(run(job, render_only=True))
    if a.compare:
        if not os.environ.get("CUDA_VISIBLE_DEVICES"):
            sys.exit("refusing to run: set CUDA_VISIBLE_DEVICES (e.g. CUDA_VISIBLE_DEVICES=0)")
        sys.exit(compare(job, a.out, steps=a.steps))
    if not a.render_only and not os.environ.get("CUDA_VISIBLE_DEVICES"):
        sys.exit("refusing to run: set CUDA_VISIBLE_DEVICES (e.g. CUDA_VISIBLE_DEVICES=0)")
    sys.exit(run(job, steps=a.steps, render_only=a.render_only))


if __name__ == "__main__":
    main()
