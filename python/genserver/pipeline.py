"""Generation logic of genserver.py (no HTTP here).

One object is generated per block TYPE (resistor id such as "R6k8"), not per cell: the same
object is reused on every cell where that type is placed, so moving blocks after a prompt
needs no new generation. Modes:

  photoreal     realistic textured meshes (GPU machine + Claude API key):
                1) Claude plans the scene: title, colours, a description of the space, and per type
                   what it is, its materials and its real height
                2) FLUX.2 klein draws a photo of the whole space (the style reference)
                3) Claude looks at that photo and writes one product-photo prompt per object
                   so every object shares the photo's materials and colours
                4) FLUX.2 klein draws each object alone on white; Claude checks the pictures and
                   bad ones are drawn again once
                5) TRELLIS image->3D turns each picture into a textured .glb
                Without a Claude key the prompts come from templates and steps 3 and 4b are skipped.
                ("flux_trellis" is accepted as another name for this mode.)
  layout        realistic textured meshes that follow the board (GPU machine; Claude key optional):
                1) the board is drawn as simple primitives: a gray board and one coloured box per block
                   (one colour per block type), seen from the entrance
                2) FLUX.2 klein turns that picture into a photo of the space in the prompt's style, with real
                   furniture where the boxes are (same camera, the prompt says what each colour is)
                3) each block type's object is cut out of that photo and redrawn alone on white (FLUX.2 klein)
                4) TRELLIS image->3D turns each picture into a textured .glb
                See layout_scene.py. ("flux_layout" is accepted as another name for this mode.)
  claude        Claude API shape programs (primitives, solid colours), no GPU
                -> .json (built by Unity at runtime) + .glb (same mesh)
  mock          instant fake shape programs (no Claude, no GPU) for building the Unity side
  mock_glb      instant fake .glb files, sized like TRELLIS output (tests the GLB import path)
"""
import concurrent.futures
import hashlib
import importlib
import json
import os
import re
import shutil
import subprocess
import sys
import time

import meshing
import mock_gen
from claude_api import ClaudeError

MODES = ("photoreal", "claude", "mock", "mock_glb", "layout")
MODE_ALIASES = {"flux_trellis": "photoreal", "flux_layout": "layout"}

# Typical real heights (m) by role word, used when Claude gives none
ROLE_HEIGHTS = [(("counter", "desk"), 1.0), (("plant", "tree", "flower"), 1.3), (("lamp", "light"), 1.6),
                (("shelf", "book", "cabinet"), 1.8), (("figure", "mannequin", "character", "statue"), 1.6),
                (("table",), 0.8), (("seat", "chair", "sofa", "bench", "stool"), 0.85),
                (("photo", "backdrop", "arch", "sign"), 2.0), (("rock", "stone"), 0.6),
                (("water", "fountain", "pond"), 0.7), (("path", "rug", "carpet"), 0.05),
                (("house", "booth", "kiosk"), 1.8)]


# Objects only, never people: a block whose role or plan names a person or a human-like figure ("character",
# "display figure", a mannequin ...) becomes an object. Words after "no" / "without" are ignored ("no people").
PERSON_WORDS = re.compile(
    r"\b(person|persons|people|man|men|woman|women|boy|boys|girl|girls|child|children|kid|kids|human(?![- ]?sized?\b)|humans|humanoid|"
    r"character|characters|figure|figures|figurine|figurines|mannequin|mannequins|manikin|manikins|dummy|dummies|"
    r"dress forms?|torso|torsos|statue|statues|bust|busts|doll|dolls|android|androids|cyborg|cyborgs|soldier|soldiers|"
    r"knight|knights|warrior|warriors|ninja|samurai|avatar|npc|customer|customers|shopper|shoppers|clerk|cashier|"
    r"shopkeeper|scarecrow|astronaut)\b|사람|캐릭터|마네킹|인형|동상|인물|피규어", re.IGNORECASE)
NEGATED = re.compile(r"\b(no|without|not|never|free of)\b(\W+\w+){1,3}", re.IGNORECASE)


def looks_like_person(*texts):
    """True when the text names a person or a human-like figure (ignoring "no people", "without a mannequin" ...)."""
    text = " ".join(t for t in texts if isinstance(t, str))
    return bool(PERSON_WORDS.search(NEGATED.sub(" ", text)))


def drop_people(plan, concept, max_h, job=None):
    """Turns every planned person or figure into a typical object of the concept that the plan does not have yet
    (template_items: a clothing rack in a clothing store, a bookshelf in a book shop ...)."""
    objs = plan.get("objects") or {}
    for tid, o in objs.items():
        if not isinstance(o, dict) or not looks_like_person(o.get("label"), o.get("prompt")):
            continue
        others = [x.get("label", "") for x in objs.values() if isinstance(x, dict) and x is not o]
        new = (template_items(concept, 1, exclude=others) or template_items(concept, 1))[0]
        if job is not None:
            job.note(f"{tid}: '{o.get('label')}' is a person or figure; objects only, so it becomes a {new['label']}")
        o.update(label=new["label"], prompt=new["prompt"], height_m=min(new["height_m"], max_h))
        if "place" in o:
            o["place"] = new["place"]
    return plan


def default_height(role, max_h):
    low = (role or "").lower()
    for words, h in ROLE_HEIGHTS:
        if any(w in low for w in words):
            return min(h, max_h)
    return min(1.0, max_h)


class GenError(Exception):
    pass


class Cancelled(Exception):
    """The client cancelled the job (POST /cancel); the worker marks it cancelled."""


CURRENT = {"job": None}   # the job the single worker thread runs now (run_jsonl registers its process there)


def check_cancel(job=None):
    job = job or CURRENT["job"]
    if job is not None and getattr(job, "cancelled", False):
        raise Cancelled()


def key_of(*parts):
    raw = json.dumps(parts, ensure_ascii=False, sort_keys=True)
    return hashlib.sha1(raw.encode("utf-8")).hexdigest()[:16]


# ---------------------------------------------------------------------------- board helpers

def board_grid(rows, cols, blocks):
    cells = {(b["row"], b["col"]): b["id"] for b in blocks}
    lines = ["      " + "".join(f"C{c + 1:<8}" for c in range(cols))]
    for r in reversed(range(rows)):
        lines.append(f"  R{r + 1}  " + "".join(f"{cells.get((r, c), '.'):<9}" for c in range(cols)))
    lines.append("  (front edge: the person stands here and walks in from this side)")
    return "\n".join(lines)


def cell_name(r, c):
    return f"R{r + 1}C{c + 1}"


def cell_pos(req, row, col):
    """Cell centre in the blockstage frame (origin = board centre, +y = away from the person)."""
    cs = req["cell_size"]
    return [round((col + 0.5) * cs - req["cols"] * cs / 2, 3), round((row + 0.5) * cs - req["rows"] * cs / 2, 3)]


def pseudo_block(req, t):
    """A blockstage-style block for one type, so gen.block_brief / gen.validated can be reused."""
    r, c = t["cells"][0] if t["cells"] else (0, 0)
    where = ", ".join(cell_name(*rc) for rc in t["cells"]) or "not on the board yet"
    role = (t.get("role") or "").strip() if req.get("plan_mode") == "roles" else ""   # list plan: the item decides
    return {"id": t["id"], "type": "unit", "role": (role + "; " if role else "") + "placed on " + where,
            "bounds": [req["cell_size"], req["cell_size"], req["max_height"]],
            "pos": cell_pos(req, r, c), "yaw": 0}


# ---------------------------------------------------------------------------- step 1: plan

def plan_prompt(concept, req, types, style):
    type_lines = []
    for t in types:
        role = (t.get("role") or "").strip()
        where = ", ".join(cell_name(*rc) for rc in t["cells"]) or "not placed yet"
        type_lines.append(f'- {t["id"]}: ' + (f'role hint "{role}"' if role else "no role hint") + f"; on {where}")
    keep = ""
    if style:
        others = ", ".join(f'{k} = {v.get("label", "")}' for k, v in style.get("objects", {}).items())
        keep = (f"\nThis scene already exists and you are adding objects to it. Keep its style: title "
                f"\"{style.get('title', '')}\", palette {', '.join(style.get('palette', []))}, "
                f"floor {style.get('env', {}).get('floor')}, wall {style.get('env', {}).get('wall')}. "
                f"Existing objects: {others or 'none'}. Return the same title, env and palette.\n")
    return f"""You plan a life-size pop-up scene that a person builds on a small board by placing blocks.
Every block TYPE stands for one kind of object, and the same object is reused on every cell where
that type is placed, so each object must fit ONE cell and read well wherever it is put.

CONCEPT: {concept}

Board seen from above ({req['rows']} rows x {req['cols']} columns; R1 is the front row nearest the person, C1 is on the left):
{board_grid(req['rows'], req['cols'], req['blocks'])}

One cell is {req['cell_size']} m x {req['cell_size']} m. Every object: footprint {req['cell_size']} x {req['cell_size']} m, height up to {req['max_height']} m.
{keep}
Block types to plan:
{chr(10).join(type_lines)}

For every block type decide what it becomes under this concept. Keep the meaning of its role hint
(a "tree" stays a tree) but restyle it for the concept. Without a role hint, choose something that
suits the concept and where the type stands. Pick ONE coherent palette of 5-7 colours for the scene.
Objects only, never people: no person, character, mannequin, dress form, statue or bust of a person, doll,
figurine or humanoid robot, not even as decoration or on display. A role hint that names a person or a
character (for example "character" or "display figure") becomes an object that suits the concept instead,
for example a clothing rack, a display stand with products, a themed sign or a piece of decor.

Output ONE JSON object and nothing else (no prose, no markdown fence):
{{"title": "<2-4 word name of the concept, same language as CONCEPT>",
  "env": {{"floor": "#rrggbb", "wall": "#rrggbb"}},
  "palette": ["#rrggbb", "..."],
  "scene_description": "<2-3 sentences in English describing a photo of the whole space: floor, walls, materials, lighting, mood>",
  "objects": {{"<type id>": {{"label": "<short name>", "prompt": "<one line in English: what it is, its main parts, real materials and colours>", "height_m": <real height in metres, at most {req['max_height']}>}}, "...": "one entry per block type"}}}}"""


def template_plan(concept, types, req, style=None):
    """Plan without Claude (photoreal when no Claude key is set)."""
    plan = {"title": (style or {}).get("title") or concept[:40], "env": (style or {}).get("env") or mock_gen.env_colours(concept),
            "palette": (style or {}).get("palette") or mock_gen.palette(concept)[:6],
            "scene_description": (style or {}).get("scene_description") or f"A pop-up store interior in the style of {concept}.",
            "objects": {}}
    for t in types:
        role = (t.get("role") or "").strip() or "decorative object"
        plan["objects"][t["id"]] = {"label": role, "prompt": f"{role} in the style of {concept}",
                                    "height_m": default_height(role, req["max_height"])}
    return plan


def make_plan(ctx, job, concept, types, style):
    job.set_message(f"planning {len(types)} object(s) with Claude")
    plan = ctx.client.ask_json(plan_prompt(concept, job.req, types, style), max_tokens=8000, model=job.req.get("model"))
    plan.setdefault("objects", {})
    env = plan.get("env") or {}
    plan["env"] = {"floor": env.get("floor") or "#cccccc", "wall": env.get("wall") or "#eeeeee"}
    if not isinstance(plan.get("palette"), list):
        plan["palette"] = []
    if not isinstance(plan.get("scene_description"), str) or not plan["scene_description"].strip():
        plan["scene_description"] = f"A pop-up store interior in the style of {concept}."
    for t in types:
        o = plan["objects"].get(t["id"])
        if not isinstance(o, dict) or not o.get("prompt"):
            role = t.get("role") or "object"
            o = plan["objects"][t["id"]] = {"label": role, "prompt": f"{role} for the concept {concept}"}
        try:
            o["height_m"] = max(0.05, min(float(o.get("height_m")), job.req["max_height"]))
        except (TypeError, ValueError):
            o["height_m"] = default_height(t.get("role"), job.req["max_height"])
    return plan


# ---------------------------------------------------------------------------- step 1: object list first
# (layout, photoreal, claude) The prompt alone decides WHAT the space contains: one call lists as many different
# objects / pieces of furniture as there are block types to make, each with the place it belongs (a wall, the
# corner, the middle, the entrance). Then each item is put on one block type by where that block stands
# (assign_items), and the scene photo and the objects are made from that list. The blocks' role hints are not used
# (start genserver with --plan roles for the older role-based plan).

PLACES = ("back wall", "left wall", "corner", "middle", "entrance", "anywhere")
WALL_PLACES = ("back wall", "left wall", "corner")

# Without Claude: typical objects per kind of space, most important first: (label, height m, place)
TEMPLATE_LISTS = [
    (r"cloth|fashion|apparel|boutique|outfit|garment|wear|dress|shoe|옷|의류|패션|신발", [
        ("clothing rack", 1.5, "back wall"), ("display table", 0.8, "middle"), ("checkout counter", 1.0, "entrance"),
        ("full-length standing mirror", 1.8, "left wall"), ("shoe display shelf", 1.6, "back wall"),
        ("fitting booth", 1.8, "corner"), ("accessory display case", 1.1, "middle"), ("bench", 0.5, "middle"),
        ("hat stand", 1.6, "anywhere"), ("standing sign", 1.6, "entrance"), ("potted plant", 1.3, "corner"),
        ("floor lamp", 1.6, "anywhere")]),
    (r"book|librar|read|책|서점|도서", [
        ("bookshelf", 1.8, "back wall"), ("reading armchair", 0.9, "middle"), ("book display table", 0.8, "middle"),
        ("checkout counter", 1.0, "entrance"), ("floor lamp", 1.6, "corner"), ("magazine rack", 1.2, "left wall"),
        ("side table", 0.6, "anywhere"), ("potted plant", 1.3, "corner"), ("bench", 0.5, "middle"),
        ("standing sign", 1.6, "entrance"), ("tall bookshelf", 1.8, "left wall"), ("bean bag", 0.6, "anywhere")]),
    (r"cafe|café|coffee|tea|bakery|dessert|카페|커피|베이커리|디저트", [
        ("coffee counter", 1.0, "entrance"), ("cafe table", 0.75, "middle"), ("pastry display case", 1.1, "entrance"),
        ("menu board stand", 1.6, "anywhere"), ("wall shelf unit", 1.8, "back wall"), ("armchair", 0.9, "middle"),
        ("bar stool", 0.8, "anywhere"), ("potted plant", 1.3, "corner"), ("floor lamp", 1.6, "corner"),
        ("bench", 0.5, "left wall"), ("side table", 0.6, "anywhere"), ("coat stand", 1.7, "anywhere")]),
    (r"forest|garden|park|nature|camp|숲|정원|공원|캠핑", [
        ("tree", 1.8, "anywhere"), ("large rock", 0.6, "anywhere"), ("bush", 0.9, "anywhere"), ("bench", 0.5, "middle"),
        ("lamp post", 1.8, "entrance"), ("flower bed", 0.5, "anywhere"), ("tree stump", 0.5, "anywhere"),
        ("small pond", 0.4, "middle"), ("signpost", 1.6, "entrance"), ("mushroom cluster", 0.5, "corner"),
        ("fallen log", 0.5, "anywhere"), ("tall grass", 1.0, "corner")]),
    (r"", [
        ("display table", 0.8, "middle"), ("shelf unit", 1.8, "back wall"), ("counter", 1.0, "entrance"),
        ("floor lamp", 1.6, "corner"), ("potted plant", 1.3, "corner"), ("display case", 1.1, "middle"),
        ("bench", 0.5, "middle"), ("standing sign", 1.6, "entrance"), ("standing mirror", 1.8, "left wall"),
        ("cabinet", 1.5, "left wall"), ("side table", 0.6, "anywhere"), ("pedestal display stand", 1.1, "anywhere")]),
]


def plan_key(concept, req):
    """The plan of one prompt + board: the object list and which block type got which item."""
    if (req.get("plan_mode") or "list") == "roles":
        return key_of("plan", 1, concept, req.get("model") or "")
    types = sorted(str(t.get("id") or "") for t in (req.get("types") or []))
    return key_of("plan", 2, concept, req.get("model") or "", layout_sig(req), types, req["rows"], req["cols"])


def list_prompt(concept, n, req, style):
    keep = ""
    if style:
        labels = [o.get("label", "") for o in (style.get("objects") or {}).values()]
        keep = (f"\nThe space already has: {', '.join(labels) or 'nothing'}. List {n} MORE objects that are not "
                f"already there, in the same style: title \"{style.get('title', '')}\", palette "
                f"{', '.join(style.get('palette', []))}. Return the same title, env, palette and scene_description.\n")
    return f"""You plan a life-size pop-up space that a person builds by putting {n} block(s) on a small board.
FIRST make the object list from the CONCEPT alone: exactly {n} different objects or pieces of furniture that this
kind of space needs, the most important first. Each item is then put on one block, so each one stands on its own
floor cell of {req['cell_size']} x {req['cell_size']} m, at most {req['max_height']} m tall, and is one whole,
free-standing piece.

CONCEPT: {concept}

The room: the entrance is at the front, there is a wall on the left and a wall at the back (they meet in the back-left
corner), and the right side is open.
{keep}
Rules:
- Objects only, never people: no person, character, mannequin, dress form, statue or bust of a person, doll,
  figurine or humanoid robot, not even as decoration or on display.
- Every item is a different kind of object, typical for this space and its style.
- Everything stands on the floor: no ceiling or hanging lights, nothing mounted on a wall, no flat rugs or mats.
- "place" says where the item belongs: "back wall", "left wall", "corner" (back-left), "middle",
  "entrance" (front, where people come in) or "anywhere".

Output ONE JSON object and nothing else (no prose, no markdown fence):
{{"title": "<2-4 word name of the concept, same language as CONCEPT>",
  "env": {{"floor": "#rrggbb", "wall": "#rrggbb"}},
  "palette": ["#rrggbb", "... 5-7 colours"],
  "scene_description": "<2-3 sentences in English describing a photo of the whole space: floor, walls, materials, lighting, mood>",
  "items": [{{"label": "<short name>", "prompt": "<one line in English: what it is, its main parts, real materials and colours>",
             "height_m": <real height in metres, at most {req['max_height']}>, "place": "<one of the places>"}},
            "... exactly {n} items"]}}"""


def similar_label(a, b):
    """'clothing rack' and 'neon clothing rack' are the same kind of object."""
    a, b = (a or "").lower().strip(), (b or "").lower().strip()
    return a == b or (len(a) > 3 and a in b) or (len(b) > 3 and b in a)


def template_items(concept, n, exclude=()):
    """Typical objects for the concept without Claude (see TEMPLATE_LISTS), none like those in exclude."""
    c = (concept or "").lower()
    pool = next(items for pattern, items in TEMPLATE_LISTS if re.search(pattern, c))
    taken = [x for x in exclude if x]
    out = []
    for size in ("", "small ", "large "):
        for label, h, place in pool:
            name = size + label
            if len(out) < n and not any(similar_label(name, x) if not size else name.lower() == x.lower() for x in taken):
                taken.append(name)
                out.append({"label": name, "prompt": f"a {name} in the style of {concept}", "height_m": h, "place": place})
    return out


def clean_items(raw, concept, n, max_h, exclude=()):
    """Claude's items -> exactly n distinct, valid items (missing ones from the template list)."""
    items, seen = [], {x.lower() for x in exclude}
    for o in raw if isinstance(raw, list) else []:
        if not isinstance(o, dict) or not str(o.get("label") or "").strip():
            continue
        if looks_like_person(o.get("label"), o.get("prompt")):   # objects only: filled from the template list
            continue
        label = str(o["label"]).strip()
        if label.lower() in seen:
            continue
        seen.add(label.lower())
        try:
            h = max(0.05, min(float(o.get("height_m")), max_h))
        except (TypeError, ValueError):
            h = default_height(label, max_h)
        place = str(o.get("place") or "anywhere").strip().lower()
        items.append({"label": label, "prompt": str(o.get("prompt") or f"a {label} in the style of {concept}").strip(),
                      "height_m": h, "place": place if place in PLACES else "anywhere"})
        if len(items) == n:
            break
    if len(items) < n:
        items += template_items(concept, n - len(items), exclude=list(seen))
    return items


def make_list(ctx, job, concept, n, style, use_cache):
    """(scene fields, n items) for the concept: from Claude (cached per concept + count), else the template list."""
    req = job.req
    exclude = [o.get("label", "") for o in ((style or {}).get("objects") or {}).values()]
    head = {"title": concept[:40], "env": mock_gen.env_colours(concept), "palette": mock_gen.palette(concept)[:6],
            "scene_description": f"A pop-up store interior in the style of {concept}."}
    claude_ok, why = ctx.client.available()
    if not claude_ok:
        job.note("Claude not set up (" + why + "): object list from the template, no photo-based art direction")
        return head, template_items(concept, n, exclude)
    model = req.get("list_model") or req.get("model")   # genserver --list-model (default sonnet)
    lk = key_of("list", 1, concept, model or "", n, sorted(exclude))
    path = os.path.join(ctx.plans_dir, "list_" + lk + ".json")
    got = ctx.load_json(path) if use_cache else None
    if not got:
        job.set_message(f"listing {n} object(s) for the concept with Claude")
        try:
            got = ctx.client.ask_json(list_prompt(concept, n, req, style), max_tokens=8000, model=model)
        except Exception as e:   # the scene still gets made, from the template list
            job.note(f"object list from Claude failed ({type(e).__name__}: {e}); using the template list")
            return head, template_items(concept, n, exclude)
        ctx.save_json(path, got)
    people = [o.get("label") for o in got.get("items") or [] if isinstance(o, dict) and looks_like_person(o.get("label"), o.get("prompt"))]
    if people:
        job.note("left out of the object list (objects only, no people): " + ", ".join(map(str, people)))
    for f in ("title", "palette", "scene_description"):
        if got.get(f):
            head[f] = got[f]
    env = got.get("env") if isinstance(got.get("env"), dict) else {}
    head["env"] = {"floor": env.get("floor") or head["env"].get("floor"), "wall": env.get("wall") or head["env"].get("wall")}
    return head, clean_items(got.get("items"), concept, n, req["max_height"], exclude)


def block_place(req, cells):
    """Where a block type stands: its first cell -> one of PLACES (the walls are behind C1 and R6)."""
    if not cells:
        return "middle"
    r, c = cells[0]
    left, back = c == 0, r == int(req["rows"]) - 1
    if left and back:
        return "corner"
    if left:
        return "left wall"
    if back:
        return "back wall"
    return "entrance" if r == 0 else "middle"


def place_score(want, at):
    if want == at:
        return 3.0
    if want in WALL_PLACES and at in WALL_PLACES:
        return 2.0
    if want == "anywhere":
        return 1.5
    if {want, at} == {"middle", "entrance"}:
        return 1.0
    return 0.0


def assign_items(items, types, req):
    """{type id: item}: every item on one block type, best place first, more important items (earlier) first."""
    places = [block_place(req, t.get("cells") or []) for t in types]
    pairs = sorted(((place_score(it.get("place", "anywhere"), places[j]), -i, -j, i, j)
                    for i, it in enumerate(items) for j in range(len(types))), reverse=True)
    used_i, used_j, out = set(), set(), {}
    for _, _, _, i, j in pairs:
        if i in used_i or j in used_j:
            continue
        used_i.add(i)
        used_j.add(j)
        out[types[j]["id"]] = dict(items[i], at=places[j])
    return out


def plan_objects(ctx, job, concept, types, use_cache):
    """The plan of this request: scene fields + objects {type id: item}. Cached per prompt + board."""
    req = job.req
    pk = plan_key(concept, req)
    cached = ctx.load_json(os.path.join(ctx.plans_dir, pk + ".json")) if use_cache else None
    if cached and all(t["id"] in (cached.get("objects") or {}) for t in types):
        plan = cached
    elif (req.get("plan_mode") or "list") == "roles":
        plan = plan_from_roles(ctx, job, concept, types, use_cache)
    else:
        style = ctx.style_of(req.get("style_of"))
        head, items = make_list(ctx, job, concept, len(types), style, use_cache)
        plan = dict(style) if style else dict(head)
        plan["objects"] = dict((style or {}).get("objects") or {})
        plan["objects"].update(assign_items(items, types, req))
        plan["items"] = list((style or {}).get("items") or []) + items
    env = plan.get("env") if isinstance(plan.get("env"), dict) else {}
    plan["env"] = {"floor": env.get("floor") or "#cccccc", "wall": env.get("wall") or "#eeeeee"}
    if not isinstance(plan.get("palette"), list):
        plan["palette"] = []
    if not isinstance(plan.get("scene_description"), str) or not plan["scene_description"].strip():
        plan["scene_description"] = f"A pop-up store interior in the style of {concept}."
    drop_people(plan, concept, req["max_height"], job)   # objects only (also fixes plans saved before this rule)
    ctx.save_json(os.path.join(ctx.plans_dir, pk + ".json"), plan)
    announce_list(ctx, job, plan, types)
    return plan


def plan_from_roles(ctx, job, concept, types, use_cache):
    """--plan roles: the older plan, one object per block type from its role hint."""
    req = job.req
    style = ctx.style_of(req.get("style_of"))
    claude_ok, why = ctx.client.available()
    if claude_ok:
        plan = make_plan(ctx, job, concept, types, style)
    elif req["mode"] == "claude":
        raise GenError(why)
    else:
        job.note("Claude not set up (" + why + "): template prompts for FLUX, no photo-based art direction")
        plan = template_plan(concept, types, req, style)
    if style:  # keep the scene style of the earlier plan, add the new objects to it
        merged = dict(style)
        merged["objects"] = dict(style.get("objects", {}))
        merged["objects"].update(plan["objects"])
        plan = merged
    return plan


def announce_list(ctx, job, plan, types):
    """The object list in the server log, in Unity's Console (job message) and in the run folder."""
    objs = plan.get("objects") or {}
    lines = []
    for t in types:
        o = objs.get(t["id"]) or {}
        where = ", ".join(cell_name(*rc) for rc in t.get("cells") or []) or "not on the board"
        lines.append(f"{t['id']} ({where}, {o.get('at') or block_place(job.req, t.get('cells') or [])}) <- "
                     f"{o.get('label', '?')} [belongs: {o.get('place', '-')}]")
    job.note(f"object list ({len(types)}):\n  " + "\n  ".join(lines))
    job.set_message("object list: " + ", ".join(f"{t['id']} = {(objs.get(t['id']) or {}).get('label', '?')}" for t in types))
    try:
        prefix = job.req.get("request_id") or job.id
        ctx.save_json(os.path.join(run_dir(ctx, job), prefix + "_objects.json"),
                      {"concept": job.req["prompt"], "title": plan.get("title"), "items": plan.get("items"),
                       "objects": {t["id"]: objs.get(t["id"]) for t in types}})
    except Exception as e:   # only a record; never stop the job for it
        job.note(f"could not save the object list in the run folder: {e}")


# ---------------------------------------------------------------------------- step 2a: shape programs (Claude)

def load_blockstage(ctx):
    """Import blockstage/gen.py and shapes.py and route gen.ask_claude through our client."""
    if ctx.gen is None:
        if not os.path.isfile(os.path.join(ctx.blockstage_dir, "gen.py")):
            raise GenError(f"blockstage not found at {ctx.blockstage_dir} (use --blockstage)")
        if ctx.blockstage_dir not in sys.path:
            sys.path.insert(0, ctx.blockstage_dir)
        gen = importlib.import_module("gen")
        shapes = importlib.import_module("shapes")

        def ask(prompt, model=None):    # replaces gen.ask_claude (which calls sys.exit on errors)
            return ctx.client.ask_json(prompt, model=model)

        gen.ask_claude = ask
        ctx.gen, ctx.shapes = gen, shapes
    return ctx.gen, ctx.shapes


def shape_prompt(gen, concept, plan, b, item):
    pal = ", ".join(plan.get("palette") or [])
    return f"""{gen.SPEC}

{gen.RULES}

Concept of the whole space: {concept}
Colours of this scene (use them): {pal or 'choose 5-7 colours that fit the concept'}
Block {gen.block_brief(b)}
The object is reused on every cell where this block type is placed, so it must work on its own.
Object to model: {item.get('label', '')}: {item.get('prompt', '')}

Return the object as {{"label": "<short name>", "prompt": "<one line>", "parts": [...]}}."""


def claude_shape(ctx, job, concept, plan, t):
    gen, shapes = load_blockstage(ctx)
    b = pseudo_block(job.req, t)
    item = plan["objects"][t["id"]]
    obj = ctx.client.ask_json(shape_prompt(gen, concept, plan, b, item), max_tokens=12000, model=job.req.get("model"))
    try:   # blockstage: validate, and ask Claude to fix the listed problems (up to 2 times)
        obj = gen.validated(b, obj, concept, job.req.get("model"))
    except (KeyError, TypeError, ValueError):
        pass   # gen.validated's log line can trip over a malformed answer; checked below
    if not isinstance(obj.get("parts"), list) or not obj["parts"]:
        raise GenError("the answer has no usable parts list")
    obj.setdefault("label", item.get("label", t["id"]))
    obj.setdefault("prompt", item.get("prompt", ""))
    return obj, shapes.validate(obj["parts"], b["bounds"])


# ---------------------------------------------------------------------------- files

def save_shape(ctx, key, obj, warnings=None):
    """Shape program -> <key>.json (+ <key>.glb). Returns the files dict."""
    path = os.path.join(ctx.files_dir, key + ".json")
    out = {"label": obj.get("label", ""), "prompt": obj.get("prompt", ""), "parts": obj["parts"]}
    with open(path, "w", encoding="utf-8") as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    files = {"json": key + ".json"}
    skipped = []
    try:
        meshing.write_glb(os.path.join(ctx.files_dir, key + ".glb"), meshing.build(obj["parts"], skipped),
                          obj.get("label", "object"))
        files["glb"] = key + ".glb"
    except Exception as e:
        skipped.append(f"glb export failed: {e}")
    if warnings is not None:
        warnings += skipped
    return files


# ---------------------------------------------------------------------------- step 2b: FLUX + TRELLIS

def run_jsonl(cmd, env, cwd, log_path, on_record):
    """Run a script that prints one JSON line per finished job; call on_record for each.
    The process is registered on the running job, so POST /cancel can stop it (then Cancelled is raised here)."""
    job = CURRENT["job"]
    check_cancel(job)
    with open(log_path, "a", encoding="utf-8") as log:
        log.write("\n$ " + " ".join(cmd) + "\n")
        log.flush()
        p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=log, text=True, encoding="utf-8",
                             errors="replace", cwd=cwd, env=env)
        if job is not None:
            job.proc = p
        try:
            for line in p.stdout:
                line = line.strip()
                if line.startswith("{") and not getattr(job, "cancelled", False):
                    try:
                        on_record(json.loads(line))
                    except json.JSONDecodeError:
                        pass
            code = p.wait()
        finally:
            if job is not None:
                job.proc = None
        check_cancel(job)
        return code


def last_error(log_path, since=0):
    """The last 'SomethingError: ...' line a script wrote to the log after byte offset 'since' (its traceback's end)."""
    try:
        with open(log_path, encoding="utf-8", errors="replace") as f:
            f.seek(since)
            lines = f.read().splitlines()
    except OSError:
        return None
    for line in reversed(lines):
        if re.match(r"^[\w.]*(Error|Exception|Interrupt)\b.*", line.strip()):
            return line.strip()[:400]
    return None


def log_size(log_path):
    try:
        return os.path.getsize(log_path)
    except OSError:
        return 0


def gpu_env(ctx):
    if not ctx.gpu:
        raise GenError("photoreal / layout need a GPU: start genserver with --gpu 0 on the GPU machine")
    if not os.path.isfile(ctx.trellis_python):
        raise GenError(f"FLUX / TRELLIS python not found: {ctx.trellis_python} (see blockstage/models/setup_trellis.sh)")
    env = os.environ.copy()
    env["CUDA_VISIBLE_DEVICES"] = ctx.gpu
    env["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID"   # GPU numbers as in nvidia-smi (CUDA's own order can differ)
    return env


# ---------------------------------------------------------------------------- run folders and delivery

def slug(text, limit=40):
    """Prompt -> folder-name part (letters of any language, digits, '-')."""
    t = re.sub(r"[^\w]+", "-", (text or "").strip().lower(), flags=re.UNICODE).strip("-_")
    return (t[:limit].rstrip("-_") or "prompt")


def run_name(req):
    """One folder per prompt + board layout, e.g. cozy-coffee-shop__6blocks-3f2a9c."""
    return f"{slug(req['prompt'])}__{len(req['blocks'])}blocks-{key_of('layout', layout_sig(req), req['rows'], req['cols'])[:6]}"


def run_dir(ctx, job):
    d = os.path.join(getattr(ctx, "runs_dir", os.path.join(ctx.out_dir, "runs")), job.req.get("run_name") or run_name(job.req))
    os.makedirs(d, exist_ok=True)
    return d


def _place(src, dst):
    """dst = src without copying when possible (hard link), else a copy."""
    if os.path.exists(dst):
        os.remove(dst)
    try:
        os.link(src, dst)
    except OSError:
        shutil.copyfile(src, dst)


def finish(ctx, job, tid, **meta):
    """
    An object's 3D file is ready. Without FBX conversion it is saved in the run folder and sent to Unity right away,
    so Unity shows each object as soon as it is made. With FBX conversion it waits for deliver_all (all objects of
    the request are converted in one Blender run).
    """
    if not ctx.fbx:
        _save_in_run(ctx, job, tid, meta)
        _send_plain(ctx, job, tid, meta)
        job.__dict__.setdefault("sent", set()).add(tid)
        return
    job.__dict__.setdefault("pending", {})[tid] = meta
    job.update_obj(tid, status="running", stage="fbx",
                   **{k: v for k, v in meta.items() if k in ("label", "prompt", "image_prompt", "height_m", "cached", "seconds")})


def _cached_file(ctx, meta, kind):
    name = (meta.get("files") or {}).get(kind)
    return os.path.join(ctx.files_dir, name) if name and os.path.isfile(os.path.join(ctx.files_dir, name)) else None


def _save_in_run(ctx, job, tid, meta):
    """The 3D files (and the object picture, if any) into the run folder as <message id>_<type>.glb / .json / ..."""
    rid = job.req.get("request_id") or job.id
    folder = run_dir(ctx, job)
    for kind, tail in (("glb", f"_{tid}.glb"), ("json", f"_{tid}.json"), ("png", f"_object_{tid}.png")):
        src = _cached_file(ctx, meta, kind)
        dst = os.path.join(folder, rid + tail)
        if src and not os.path.exists(dst):
            try:
                _place(src, dst)
            except OSError as e:
                job.note(f"could not save {dst}: {e}")


def _send_plain(ctx, job, tid, meta):
    """Marks the object done with its .glb / .json, served as /files/<message id>_<type>.<ext>."""
    rid = job.req.get("request_id") or job.id
    info = {k: v for k, v in meta.items() if k not in ("files", "status", "stage")}
    out = {}
    for kind in ("glb", "json"):
        src = _cached_file(ctx, meta, kind)
        if src:
            name = f"{rid}_{tid}{os.path.splitext(src)[1]}"
            try:
                _place(src, os.path.join(ctx.files_dir, name))
                out[kind] = name
            except OSError:
                out[kind] = os.path.basename(src)
    job.update_obj(tid, **dict(info, status="done", stage=None, files=out))


def deliver_all(ctx, job):
    """
    After all objects of the request are made. With FBX conversion: copy the 3D files into the run folder, turn every
    .glb into .fbx with Blender (one run for all) or assimp, and send Unity only the .fbx files (as
    /files/<message id>_<type>.fbx); if a conversion fails, the .glb / .json is sent. Always: write the run folder's
    <message id>_info.json with what was sent.
    """
    pend = job.__dict__.get("pending") or {}
    sent = job.__dict__.get("sent") or set()
    if not pend and not sent:
        return
    rid = job.req.get("request_id") or job.id
    folder = run_dir(ctx, job)
    log_path = os.path.join(ctx.logs_dir, job.id + ".log")

    for tid, meta in pend.items():
        _save_in_run(ctx, job, tid, meta)

    # .glb -> .fbx (kept next to the cached .glb, so the same object is not converted twice)
    todo = []
    if ctx.fbx:
        for tid, meta in pend.items():
            glb = _cached_file(ctx, meta, "glb")
            if glb and not os.path.isfile(os.path.splitext(glb)[0] + ".fbx"):
                todo.append({"in": glb, "out": os.path.splitext(glb)[0] + ".fbx"})
    if todo:
        tool, exe = ctx.fbx
        job.set_message(f"{tool}: {len(todo)} .glb -> .fbx")
        if tool == "assimp":
            for t in todo:   # assimp export <in> <out> -ffbx : one file per run, well under a second each
                try:
                    r = subprocess.run([exe, "export", t["in"], t["out"], "-ffbx"], capture_output=True, text=True,
                                       timeout=300)
                    with open(log_path, "a", encoding="utf-8") as f:
                        f.write(r.stdout + r.stderr)
                    if r.returncode != 0 or not os.path.isfile(t["out"]):
                        tail = (r.stderr or r.stdout or "").strip().splitlines()[-1:]
                        job.note(f"FBX conversion failed for {os.path.basename(t['in'])}: {tail}")
                except (OSError, subprocess.SubprocessError) as e:
                    job.note(f"FBX conversion failed for {os.path.basename(t['in'])}: {e}")
        else:
            path = os.path.join(ctx.logs_dir, job.id + "_fbx.json")
            ctx.save_json(path, todo)
            cmd = ([exe, "-b", "--factory-startup", "-P", ctx.fbx_script, "--", path] if tool == "blender"
                   else [exe, ctx.fbx_script, path])

            def on_rec(rec):
                if not rec.get("ok"):
                    job.note(f"FBX conversion failed for {os.path.basename(todo[rec['index']]['in'])}: {rec.get('error')}")
            run_jsonl(cmd, os.environ.copy(), os.path.dirname(ctx.fbx_script), log_path, on_rec)

    # send: .fbx when there is one, else what we have
    for tid, meta in pend.items():
        glb = _cached_file(ctx, meta, "glb")
        fbx = os.path.splitext(glb)[0] + ".fbx" if glb else None
        if fbx and os.path.isfile(fbx):
            name = f"{rid}_{tid}.fbx"
            try:
                _place(fbx, os.path.join(folder, name))
                _place(fbx, os.path.join(ctx.files_dir, name))
                info = {k: v for k, v in meta.items() if k not in ("files", "status", "stage")}
                job.update_obj(tid, **dict(info, status="done", stage=None, kind="fbx", files={"fbx": name}))
                continue
            except OSError as e:
                job.note(f"could not place {name}: {e}")
        job.note(f"{tid}: no .fbx, sending the .glb / .json instead")
        _send_plain(ctx, job, tid, meta)

    # a small record of this message in the run folder (layout mode writes a fuller one itself)
    info_path = os.path.join(folder, rid + "_info.json")
    rec = ctx.load_json(info_path) or {"message_id": rid, "prompt": job.req["prompt"], "mode": job.req["mode"],
                                       "blocks": job.req["blocks"]}
    rec["delivered"] = {tid: job.obj(tid).get("files") for tid in list(pend) + sorted(sent)}
    ctx.save_json(info_path, rec)
    job.set_message(f"saved in out/runs/{os.path.basename(folder)}/")


# ---------------------------------------------------------------------------- the job runner

def layout_sig(req):
    return sorted((b["row"], b["col"], b["id"]) for b in req["blocks"])


def mesh_engine(ctx):
    """Which image->3D script makes the meshes, for the cache key: "" for run_trellis.py (TRELLIS v1, keeps the old
    keys), else the script name and its TRELLIS2_* settings, so TRELLIS.2 never reuses TRELLIS v1 objects."""
    script = os.path.basename(getattr(ctx, "trellis_script", "") or "")
    if script in ("", "run_trellis.py"):
        return ""
    return [script, sorted((k, v) for k, v in os.environ.items()
                           if k.startswith("TRELLIS2_") and k not in ("TRELLIS2_WEIGHTS", "TRELLIS2_REPO"))]


def obj_key(mode, concept, req, t, engine="", item=None):
    extra = [layout_sig(req), req["rows"], req["cols"], req.get("layout_marker") or "flat"] if mode == "layout" else []
    if engine and mode in ("photoreal", "layout"):
        extra.append(engine)
    if item is not None:   # planned modes: the object is the list item (layout: cut out at this type's cells)
        return key_of("obj", 2, mode, concept, item.get("label") or "", item.get("prompt") or "", item.get("height_m"),
                      req["cell_size"], req["max_height"], req.get("model") or "", req.get("seed", 0),
                      t["id"] if mode == "layout" else "", *extra)
    return key_of("obj", 1, mode, concept, t["id"], t.get("role") or "", t.get("prompt") or "",
                  req["cell_size"], req["max_height"], req.get("model") or "", req.get("seed", 0), *extra)


def run_job(ctx, job):
    CURRENT["job"] = job
    try:
        _generate(ctx, job)
    finally:
        CURRENT["job"] = None
        if not getattr(job, "cancelled", False):
            try:
                deliver_all(ctx, job)
            except Exception as e:   # never hide the generation error behind a delivery error
                job.note(f"delivery failed: {type(e).__name__}: {e}")
                for tid in (job.__dict__.get("pending") or {}):
                    if job.obj(tid)["status"] != "done":
                        job.update_obj(tid, status="error", stage=None, error=f"delivery failed: {e}")


def use_measured_env(ctx, job):
    """Floor / wall colours measured in an earlier scene photo of this prompt + layout (out/runs/<run>/env.json)."""
    measured = ctx.load_json(os.path.join(run_dir(ctx, job), "env.json"))
    if measured:
        job.set_env(measured)


def _generate(ctx, job):
    req, mode, concept = job.req, job.req["mode"], job.req["prompt"]
    types = job.types
    use_cache = not req.get("no_cache")
    if mode in ("mock", "mock_glb"):
        run_mock(ctx, job, concept, types, use_cache)
        return

    # 1) the object list from the prompt, one item per block type, put on the blocks by where they stand
    plan = plan_objects(ctx, job, concept, types, use_cache)
    check_cancel(job)
    job.set_scene(plan)
    if mode == "layout":
        use_measured_env(ctx, job)

    # 2) objects already made for the same item come from the cache, the rest are made from the list
    todo = []
    for t in types:
        item = plan["objects"][t["id"]]
        if t.get("prompt"):       # a prompt given by the caller for this type wins
            item = dict(item, prompt=t["prompt"])
            plan["objects"][t["id"]] = item
        k = obj_key(mode, concept, req, t, mesh_engine(ctx), item)
        meta = ctx.cache_get(k) if use_cache else None
        if meta and looks_like_person(meta.get("label"), meta.get("prompt")):
            job.note(f"{t['id']}: the stored '{meta.get('label')}' is a person or figure; making an object instead")
            meta = None
        if meta:
            finish(ctx, job, t["id"], cached=True,
                   **{f: meta[f] for f in ("kind", "label", "prompt", "files", "height_m", "image_prompt") if f in meta})
            continue
        todo.append((t, k))
        job.update_obj(t["id"], label=item.get("label", ""), prompt=item.get("prompt", ""),
                       height_m=item.get("height_m"))
    if not todo:
        if mode == "photoreal":
            attach_concept_photo(ctx, job, concept, plan)
        return

    if mode == "claude":
        run_claude_shapes(ctx, job, concept, plan, todo)
    elif mode == "layout":
        run_layout(ctx, job, concept, plan, todo)
    else:
        run_photoreal(ctx, job, concept, plan, todo)


def run_mock(ctx, job, concept, types, use_cache):
    """mock / mock_glb: fake objects per block type from its role (no list, no AI)."""
    req, mode = job.req, job.req["mode"]
    job.set_scene({"title": "mock: " + concept[:30], "env": mock_gen.env_colours(concept)})
    for t in types:
        k = obj_key(mode, concept, req, t, mesh_engine(ctx))
        meta = ctx.cache_get(k) if use_cache else None
        if meta:
            finish(ctx, job, t["id"], cached=True,
                   **{f: meta[f] for f in ("kind", "label", "prompt", "files", "height_m", "image_prompt") if f in meta})
            continue
        check_cancel(job)
        job.update_obj(t["id"], status="running")
        job.set_message(f"mock {t['id']}")
        time.sleep(ctx.mock_delay)
        check_cancel(job)
        obj = mock_gen.mock_object(t["id"], t.get("role"), concept, req["cell_size"], req["max_height"])
        height = round(meshing.bounds(meshing.build(obj["parts"]))[1][2], 3)
        if mode == "mock":
            files, kind = save_shape(ctx, k, obj), "shape"
        else:
            mock_gen.mock_glb(obj, os.path.join(ctx.files_dir, k + ".glb"))
            files, kind = {"glb": k + ".glb"}, "glb"
        meta = {"kind": kind, "label": obj["label"], "prompt": obj["prompt"], "files": files, "height_m": height}
        ctx.cache_put(k, meta)
        finish(ctx, job, t["id"], **meta)


def run_claude_shapes(ctx, job, concept, plan, todo):
    load_blockstage(ctx)
    job.set_message(f"modelling {len(todo)} object(s) with Claude")
    for t, _ in todo:
        job.update_obj(t["id"], status="running")

    def one(t, k):
        t0 = time.time()
        obj, problems = claude_shape(ctx, job, concept, plan, t)
        warnings = [f"validator: {p}" for p in problems[:5]]
        files = save_shape(ctx, k, obj, warnings)
        meta = {"kind": "shape", "label": obj.get("label", ""), "prompt": obj.get("prompt", ""), "files": files}
        ctx.cache_put(k, meta)
        return meta, warnings, time.time() - t0

    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, ctx.parallel)) as pool:
        futs = {pool.submit(one, t, k): t for t, k in todo}
        for fut in concurrent.futures.as_completed(futs):
            t = futs[fut]
            try:
                meta, warnings, secs = fut.result()
                finish(ctx, job, t["id"], seconds=round(secs, 1), warnings=warnings, **meta)
            except (ClaudeError, GenError, Exception) as e:
                job.update_obj(t["id"], status="error", error=f"{type(e).__name__}: {e}")


# ---------------------------------------------------------------------------- photoreal

def scene_key(concept, req, plan):
    return key_of("scene", 1, concept, plan.get("scene_description", ""), req.get("seed", 0))


def attach_concept_photo(ctx, job, concept, plan):
    sk = scene_key(concept, job.req, plan)
    for ext in ("png", "jpg"):
        name = f"{sk}_concept.{ext}"
        if os.path.isfile(os.path.join(ctx.files_dir, name)):
            job.set_scene_file("concept_" + ext, name)
    return sk


def art_direction_prompt(concept, plan, items):
    lines = [f'- {t["id"]}: {plan["objects"][t["id"]].get("label", "")}: {plan["objects"][t["id"]].get("prompt", "")}'
             for t, _ in items]
    return f"""The image is a concept photo of a pop-up space for the concept "{concept}".
Each object below will be drawn alone as a product photo by an image model and then turned into a 3D model.
For every object write the image prompt so that the object clearly belongs in this photo: the same materials,
colours, finishes and style. Describe the whole object (shape, parts, materials, colours, texture), in English,
one or two sentences, no background, no people or human figures (no mannequins), no text on it. Keep each object's
function from its label.
Also give its real height in metres (at most {plan.get("max_height", 2.4)}).

Objects:
{chr(10).join(lines)}

Output ONE JSON object and nothing else:
{{"objects": {{"<id>": {{"image_prompt": "...", "height_m": <number>}}, "...": "one entry per object"}}}}"""


def check_prompt(items, labels):
    lines = [f"Image {n + 1}: {tid} = {labels[tid]}" for n, (tid, _) in enumerate(items)]
    return f"""These images are product photos that will be turned into 3D models, in this order:
{chr(10).join(lines)}

For each image answer whether it shows exactly ONE complete object that matches its name, fully inside the frame,
on a plain light background, with no people, no text and no second object. A good 3D model needs all of that.

Output ONE JSON object and nothing else:
{{"<id>": {{"ok": true or false, "reason": "<a few words>"}}, "...": "one entry per image"}}"""


def run_photoreal(ctx, job, concept, plan, todo):
    env = gpu_env(ctx)
    req = job.req
    seed = int(req.get("seed", 0))
    log_path = os.path.join(ctx.logs_dir, job.id + ".log")
    flux_dir = os.path.dirname(ctx.flux_script)
    claude_ok = ctx.client.available()[0]
    sees = claude_ok and ctx.client.sees_images
    plan.setdefault("max_height", req["max_height"])

    def flux(jobs, label):
        """Run FLUX jobs; returns {index: True/False}."""
        path = os.path.join(ctx.logs_dir, f"{job.id}_{label}.json")
        ctx.save_json(path, jobs)
        result = {}

        t0 = time.time()

        def on_rec(rec):
            result[rec["index"]] = bool(rec.get("ok"))
            if rec.get("load_s"):
                job.note(f"timing: FLUX {label}: process start + model load {time.time() - t0:.0f} s (load {rec['load_s']} s)")
            if not rec.get("ok"):
                job.note(f"FLUX {label} {rec['index']}: {rec.get('error')}")
        run_jsonl([ctx.trellis_python, ctx.flux_script, "--jobs", path], env, flux_dir, log_path, on_rec)
        job.note(f"timing: FLUX {label}: {len(jobs)} image(s) in {time.time() - t0:.0f} s")
        return result

    # 1) photo of the whole space
    sk = attach_concept_photo(ctx, job, concept, plan)
    c_png = os.path.join(ctx.files_dir, f"{sk}_concept.png")
    c_jpg = os.path.join(ctx.files_dir, f"{sk}_concept.jpg")
    if not os.path.isfile(c_png):
        job.set_message("FLUX.2 klein: photo of the whole space")
        flux([{"prompt": f"{plan.get('scene_description', '')} Concept: {concept}.", "out": c_png, "preview": c_jpg,
               "kind": "scene", "seed": seed}], "scene")
        attach_concept_photo(ctx, job, concept, plan)

    # 2) Claude turns the photo into one image prompt per object
    prompts = {t["id"]: plan["objects"][t["id"]].get("prompt", "") for t, _ in todo}
    if sees and os.path.isfile(c_jpg):
        job.set_message("Claude: object prompts from the concept photo")
        try:
            ans = ctx.client.ask_json(art_direction_prompt(concept, plan, todo), images=[c_jpg],
                                      max_tokens=6000, model=req.get("model"))
            for tid, o in (ans.get("objects") or {}).items():
                if tid in prompts and isinstance(o, dict) and str(o.get("image_prompt") or "").strip():
                    prompts[tid] = str(o["image_prompt"]).strip()
                    try:
                        plan["objects"][tid]["height_m"] = max(0.05, min(float(o.get("height_m")), req["max_height"]))
                    except (TypeError, ValueError):
                        pass
        except ClaudeError as e:
            job.note(f"art direction skipped: {e}")
    for t, _ in todo:
        job.update_obj(t["id"], image_prompt=prompts[t["id"]], height_m=plan["objects"][t["id"]].get("height_m"))

    # 3) one product photo per object
    def draw(items, seed_add, extra=None):
        jobs = []
        for t, k in items:
            label = plan["objects"][t["id"]].get("label", "")
            text = f"{label}: {prompts[t['id']]}" + (f" Avoid: {extra[t['id']]}." if extra and extra.get(t["id"]) else "")
            jobs.append({"prompt": text, "out": os.path.join(ctx.files_dir, k + ".png"),
                         "preview": os.path.join(ctx.files_dir, k + ".jpg"), "seed": seed + seed_add})
            job.update_obj(t["id"], status="running", stage="image")
        res = flux(jobs, "objects" if not seed_add else "redraw")
        return [items[i] for i, ok in sorted(res.items()) if ok]

    job.set_message(f"FLUX.2 klein: {len(todo)} object photo(s)")
    drawn = draw(todo, 0)
    for t, k in todo:
        if (t, k) not in drawn:
            job.update_obj(t["id"], status="error", error="FLUX made no image (see logs)")

    # 4) Claude checks the photos; bad ones are drawn once more with another seed
    if sees and ctx.check_images and drawn:
        job.set_message("Claude: checking the object photos")
        labels = {t["id"]: plan["objects"][t["id"]].get("label", "") for t, _ in drawn}
        try:
            verdict = ctx.client.ask_json(check_prompt([(t["id"], k) for t, k in drawn], labels),
                                          images=[os.path.join(ctx.files_dir, k + ".jpg") for _, k in drawn],
                                          max_tokens=3000, model=req.get("model"))
            bad = [(t, k) for t, k in drawn
                   if isinstance(verdict.get(t["id"]), dict) and verdict[t["id"]].get("ok") is False]
            if bad:
                reasons = {t["id"]: str(verdict[t["id"]].get("reason") or "") for t, _ in bad}
                job.set_message(f"FLUX.2 klein: drawing {len(bad)} photo(s) again")
                for t, _ in bad:
                    job.note(f"{t['id']} photo redrawn: {reasons[t['id']]}")
                draw(bad, 1, reasons)    # keep the old picture if the new one fails
        except ClaudeError as e:
            job.note(f"photo check skipped: {e}")
    for t, k in drawn:
        job.update_obj(t["id"], stage="mesh", files={"png": k + ".png"})

    # 5) TRELLIS: photo -> textured mesh
    run_trellis(ctx, job, plan, drawn, prompts, env, seed, log_path)


# errors worth a second try in a new TRELLIS process (GPU memory, CUDA, a crashed process)
RETRY_ERRORS = ("out of memory", "cuda", "accelerator", "stopped")


def run_trellis(ctx, job, plan, drawn, prompts, env, seed, log_path):
    """TRELLIS image->3D for [(type, key)] whose <key>.png exists; finishes those objects (done / error).
    Objects that fail with a GPU error get one more try in a new process (fresh CUDA state, low-VRAM mode)."""
    if not drawn:
        return
    failed = trellis_pass(ctx, job, plan, drawn, prompts, env, seed, log_path, "")
    again = [(t, k) for t, k, err in failed if any(w in err.lower() for w in RETRY_ERRORS)]
    if again:
        ids = {t["id"] for t, _ in again}
        first_err = next(err for t, _, err in failed if t["id"] in ids)
        job.note(f"TRELLIS: {', '.join(sorted(ids))} failed ({first_err[:160]}); trying again in a new process")
        for t, _ in again:
            job.update_obj(t["id"], status="running", stage="mesh (second try)")
        failed = [f for f in failed if f[0]["id"] not in ids] + \
            trellis_pass(ctx, job, plan, again, prompts, dict(env, TRELLIS2_LOW_VRAM="1"), seed, log_path, "_retry")
    for t, _, err in failed:
        job.update_obj(t["id"], status="error", error="TRELLIS: " + err)


def trellis_pass(ctx, job, plan, drawn, prompts, env, seed, log_path, suffix):
    """One TRELLIS process for [(type, key)]; finishes the objects it makes. Returns [(type, key, error)] of the rest."""
    trellis_jobs = [{"image": os.path.join(ctx.files_dir, k + ".png"), "out": os.path.join(ctx.files_dir, k + ".glb"),
                     "seed": seed} for _, k in drawn]
    path = os.path.join(ctx.logs_dir, job.id + "_trellis" + suffix + ".json")
    ctx.save_json(path, trellis_jobs)
    job.set_message(f"TRELLIS: {len(drawn)} mesh(es)" + (" (second try)" if suffix else ""))
    seen = set()
    errors = {}

    t0 = time.time()

    def on_trellis(rec):
        t, k = drawn[rec["index"]]
        seen.add(rec["index"])
        if rec.get("load_s"):
            job.note(f"timing: TRELLIS process start + model load {time.time() - t0 - (rec.get('gen_s') or 0) - (rec.get('export_s') or 0):.0f} s "
                     f"(load {rec['load_s']} s)")
        if rec.get("fallback_pipeline"):
            job.note(f"{t['id']}: out of GPU memory (peak {rec.get('oom_peak_gb')} GB); made with the "
                     f"{rec['fallback_pipeline']} pipeline instead (less detail)")
        elif rec.get("ok") and rec.get("oom_retry"):
            job.note(f"{t['id']}: out of GPU memory (peak {rec.get('oom_peak_gb')} GB); made again with "
                     f"{rec['oom_retry']}")
        elif rec.get("ok") and rec.get("full_tokens"):
            job.note(f"{t['id']}: detailed shape ({rec['full_tokens']} tokens, limit {rec.get('token_limit')}); "
                     f"made at resolution {rec.get('resolution')} to fit in GPU memory")
        if rec.get("ok"):
            job.note(f"timing: TRELLIS {t['id']}: {rec.get('gen_s')} s 3D + {rec.get('export_s')} s texture bake / export")
            item = plan["objects"][t["id"]]
            meta = {"kind": "glb", "label": item.get("label", ""), "prompt": item.get("prompt", ""),
                    "image_prompt": prompts.get(t["id"], ""), "height_m": item.get("height_m"),
                    "files": {"glb": k + ".glb", "png": k + ".png"}}
            ctx.cache_put(k, meta)
            finish(ctx, job, t["id"], stage=None, seconds=rec.get("gen_s"), **meta)
        else:
            errors[rec["index"]] = str(rec.get("error"))
            job.note(f"{t['id']}: TRELLIS error: {errors[rec['index']][:300]}")

    start = log_size(log_path)
    run_jsonl([ctx.trellis_python, ctx.trellis_script, "--jobs", path], env,
              os.path.dirname(ctx.trellis_script), log_path, on_trellis)
    crash = None
    for i in range(len(drawn)):
        if i not in seen:
            crash = crash or last_error(log_path, start) or f"see logs/{job.id}.log"
            errors[i] = "TRELLIS stopped: " + crash
    return [(drawn[i][0], drawn[i][1], errors[i]) for i in sorted(errors)]


# ---------------------------------------------------------------------------- layout mode

def run_layout(ctx, job, concept, plan, todo):
    """Board layout picture -> FLUX scene photo -> one cut-out object photo per type -> TRELLIS (see layout_scene.py)."""
    env = gpu_env(ctx)
    req = job.req
    seed = int(req.get("seed", 0))
    log_path = os.path.join(ctx.logs_dir, job.id + ".log")
    script = os.path.join(os.path.dirname(ctx.flux_script), "layout_scene.py")
    out_dir = run_dir(ctx, job)
    prefix = req.get("request_id") or job.id     # pictures: <out>/runs/<run>/<message id>_layout.png, ..._scene.png ...
    # an object picture cut out by an earlier run of the same prompt + board (its 3D step failed there, e.g. out of
    # GPU memory) is used again: sending the same prompt again then only runs TRELLIS for the missing objects
    reused = [] if req.get("no_cache") else \
        [(t, k) for t, k in todo if os.path.isfile(os.path.join(ctx.files_dir, k + ".png"))
         and os.path.getsize(os.path.join(ctx.files_dir, k + ".png")) > 0]
    if reused:
        job.note("object picture from an earlier run, 3D step only: " + ", ".join(t["id"] for t, _ in reused))
        for t, _ in reused:
            job.update_obj(t["id"], status="running", stage="mesh")
        todo = [x for x in todo if x not in reused]
        if not todo:
            run_trellis(ctx, job, plan, reused, {}, env, seed, log_path)
            return
    spec = {"prompt": concept, "scene_description": plan.get("scene_description", ""), "seed": seed,
            "rows": req["rows"], "cols": req["cols"], "cell": req["cell_size"], "max_height": req["max_height"],
            "out_dir": out_dir, "prefix": prefix, "marker": req.get("layout_marker") or "flat",
            "blocks": [{"row": b["row"], "col": b["col"], "id": b["id"]} for b in req["blocks"]],
            "types": []}
    for t, k in todo:
        item = plan["objects"][t["id"]]
        spec["types"].append({"id": t["id"], "label": item.get("label") or t.get("role") or t["id"],
                              "prompt": item.get("prompt", ""), "height_m": item.get("height_m"),
                              "out": os.path.join(ctx.files_dir, k + ".png"), "preview": os.path.join(ctx.files_dir, k + ".jpg")})
        job.update_obj(t["id"], status="running", stage="layout")
    # types already done (cache) still stand on the board, so their boxes are drawn too
    for o in job.objects.values():
        if o["id"] not in {t["id"] for t, _ in todo}:
            spec["types"].append({"id": o["id"], "label": o.get("label") or o.get("role") or o["id"],
                                  "height_m": o.get("height_m"), "skip": True})
    path = os.path.join(ctx.logs_dir, job.id + "_layout.json")
    ctx.save_json(path, spec)

    by_id = {t["id"]: (t, k) for t, k in todo}
    prompts = {}
    drawn = list(reused)
    failure = {"error": None}

    def on_rec(rec):
        step = rec.get("step")
        if step == "layout" and rec.get("ok"):
            job.note("layout drawing saved: " + rec["out"])
            job.set_message("FLUX.2 klein: photo of the space from the board layout")
            for t, _ in todo:
                job.update_obj(t["id"], stage="scene")
        elif step == "scene":
            if rec.get("ok"):
                job.note("scene photo saved: " + rec["out"])
                job.note(f"timing: layout FLUX model load {rec.get('load_s')} s, scene photo {rec.get('gen_s')} s")
                job.note("scene prompt: " + rec.get("prompt", ""))
                if rec.get("env"):
                    job.set_env(rec["env"])
                    ctx.save_json(os.path.join(run_dir(ctx, job), "env.json"), rec["env"])
                    job.note("floor / wall colours from the photo: " + json.dumps(rec["env"]))
                job.set_message(f"FLUX.2 klein: cutting out {len(todo)} object(s) from the photo")
                for t, _ in todo:
                    job.update_obj(t["id"], stage="object image")
            else:
                failure["error"] = "FLUX scene photo failed: " + str(rec.get("error"))
                job.note(failure["error"])
        elif step == "object" and rec.get("id") in by_id:
            t, k = by_id[rec["id"]]
            if rec.get("ok"):
                prompts[t["id"]] = rec.get("prompt", "")
                job.update_obj(t["id"], stage="mesh", image_prompt=prompts[t["id"]])
                drawn.append((t, k))
                if rec.get("cell"):
                    job.note(f"{t['id']}: object cut from {rec['cell']} of the photo")
            else:
                job.update_obj(t["id"], status="error", error="FLUX object picture: " + str(rec.get("error")))

    job.set_message("drawing the board layout")
    start = log_size(log_path)
    code = run_jsonl([ctx.trellis_python, script, "--job", path], env, os.path.dirname(script), log_path, on_rec)
    if not failure["error"] and code:
        crash = last_error(log_path, start)
        failure["error"] = "layout_scene.py stopped: " + (crash or f"exit code {code}, see logs/{job.id}.log")
        job.note(failure["error"])
    for t, k in todo:
        if (t, k) not in drawn and job.obj(t["id"])["status"] != "error":
            job.update_obj(t["id"], status="error", error=failure["error"] or f"no object picture (see logs/{job.id}.log)")
    run_trellis(ctx, job, plan, drawn, prompts, env, seed, log_path)
