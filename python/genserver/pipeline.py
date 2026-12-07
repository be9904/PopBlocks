"""Generation logic of genserver.py (no HTTP here).

One object is generated per block TYPE (resistor id such as "R1k"), not per cell: the same
object is reused on every cell where that type is placed, so moving blocks after a prompt
needs no new generation. Modes:

  claude        main path, Claude API for everything:
                1) plan: concept + board -> title, floor/wall colours, palette, one line per type
                2) one shape program per type (blockstage SHAPE_SPEC.md), in parallel,
                   checked with blockstage's validator and fixed by Claude if needed
                -> .json (built by Unity at runtime) + .glb (same mesh, for import / viewers)
  flux_trellis  option, GPU: Claude plan (template prompts if Claude is not set up)
                -> FLUX.2 klein image per type -> TRELLIS image->3D -> textured .glb (+ .png)
  mock          instant fake shape programs (no Claude, no GPU) for building the Unity side
  mock_glb      instant fake .glb files, normalised like TRELLIS output (tests the GLB path)
"""
import concurrent.futures
import hashlib
import importlib
import json
import os
import subprocess
import sys
import time

import meshing
import mock_gen
from claude_api import ClaudeError

MODES = ("claude", "flux_trellis", "mock", "mock_glb")


class GenError(Exception):
    pass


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
    role = (t.get("role") or "").strip()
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

Output ONE JSON object and nothing else (no prose, no markdown fence):
{{"title": "<2-4 word name of the concept, same language as CONCEPT>",
  "env": {{"floor": "#rrggbb", "wall": "#rrggbb"}},
  "palette": ["#rrggbb", "..."],
  "objects": {{"<type id>": {{"label": "<short name>", "prompt": "<one line: what it is, its main parts, materials and colours>"}}, "...": "one entry per block type"}}}}"""


def template_plan(concept, types, style=None):
    """Plan without Claude (flux_trellis when Claude is not configured)."""
    plan = {"title": (style or {}).get("title") or concept[:40], "env": (style or {}).get("env") or mock_gen.env_colours(concept),
            "palette": (style or {}).get("palette") or mock_gen.palette(concept)[:6], "objects": {}}
    for t in types:
        role = (t.get("role") or "").strip() or "decorative object"
        plan["objects"][t["id"]] = {"label": role, "prompt": f"{role} in the style of {concept}"}
    return plan


def make_plan(ctx, job, concept, types, style):
    job.set_message(f"planning {len(types)} object(s) with Claude")
    plan = ctx.client.ask_json(plan_prompt(concept, job.req, types, style), max_tokens=8000, model=job.req.get("model"))
    plan.setdefault("objects", {})
    env = plan.get("env") or {}
    plan["env"] = {"floor": env.get("floor") or "#cccccc", "wall": env.get("wall") or "#eeeeee"}
    if not isinstance(plan.get("palette"), list):
        plan["palette"] = []
    for t in types:
        o = plan["objects"].get(t["id"])
        if not isinstance(o, dict) or not o.get("prompt"):
            role = t.get("role") or "object"
            plan["objects"][t["id"]] = {"label": role, "prompt": f"{role} for the concept {concept}"}
    return plan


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
    """Run a script that prints one JSON line per finished job; call on_record for each."""
    with open(log_path, "a", encoding="utf-8") as log:
        log.write("\n$ " + " ".join(cmd) + "\n")
        log.flush()
        p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=log, text=True, encoding="utf-8",
                             errors="replace", cwd=cwd, env=env)
        for line in p.stdout:
            line = line.strip()
            if line.startswith("{"):
                try:
                    on_record(json.loads(line))
                except json.JSONDecodeError:
                    pass
        return p.wait()


def gpu_env(ctx):
    if not ctx.gpu:
        raise GenError("flux_trellis needs a GPU: start genserver with --gpu 0 on the GPU machine")
    if not os.path.isfile(ctx.trellis_python):
        raise GenError(f"TRELLIS venv python not found: {ctx.trellis_python} (see blockstage/models/setup_trellis.sh)")
    env = os.environ.copy()
    env["CUDA_VISIBLE_DEVICES"] = ctx.gpu
    return env


# ---------------------------------------------------------------------------- the job runner

def obj_key(mode, concept, req, t):
    return key_of("obj", 1, mode, concept, t["id"], t.get("role") or "", t.get("prompt") or "",
                  req["cell_size"], req["max_height"], req.get("model") or "", req.get("seed", 0))


def plan_key(concept, req):
    return key_of("plan", 1, concept, req.get("model") or "")


def run_job(ctx, job):
    req, mode, concept = job.req, job.req["mode"], job.req["prompt"]
    types = job.types
    use_cache = not req.get("no_cache")
    todo = []
    for t in types:
        k = obj_key(mode, concept, req, t)
        meta = ctx.cache_get(k) if use_cache else None
        if meta:
            job.update_obj(t["id"], status="done", cached=True, **{f: meta[f] for f in ("kind", "label", "prompt", "files") if f in meta})
        else:
            todo.append((t, k))
    if not todo:
        plan = ctx.load_json(os.path.join(ctx.plans_dir, plan_key(concept, req) + ".json"))
        if plan:
            job.set_scene(plan)
        else:
            job.set_scene({"title": concept[:40], "env": mock_gen.env_colours(concept)})
        return

    if mode in ("mock", "mock_glb"):
        job.set_scene({"title": "mock: " + concept[:30], "env": mock_gen.env_colours(concept)})
        for t, k in todo:
            job.update_obj(t["id"], status="running")
            job.set_message(f"mock {t['id']}")
            time.sleep(ctx.mock_delay)
            obj = mock_gen.mock_object(t["id"], t.get("role"), concept, req["cell_size"], req["max_height"])
            if mode == "mock":
                files, kind = save_shape(ctx, k, obj), "shape"
            else:
                mock_gen.mock_glb(obj, os.path.join(ctx.files_dir, k + ".glb"))
                files, kind = {"glb": k + ".glb"}, "glb"
            meta = {"kind": kind, "label": obj["label"], "prompt": obj["prompt"], "files": files}
            ctx.cache_put(k, meta)
            job.update_obj(t["id"], status="done", **meta)
        return

    # --- plan (shared by claude and flux_trellis)
    style = ctx.style_of(req.get("style_of"))
    pk = plan_key(concept, req)
    cached_plan = ctx.load_json(os.path.join(ctx.plans_dir, pk + ".json")) if use_cache else None
    base = style or cached_plan
    claude_ok, why = ctx.client.available()
    todo_types = [t for t, _ in todo]
    if claude_ok:
        plan = make_plan(ctx, job, concept, todo_types, base)
    elif mode == "claude":
        raise GenError(why)
    else:
        job.set_message("Claude not set up: template prompts for FLUX")
        plan = template_plan(concept, todo_types, base)
    if base:  # keep the scene style of the earlier plan, add the new objects to it
        merged = dict(base)
        merged["objects"] = dict(base.get("objects", {}))
        merged["objects"].update(plan["objects"])
        plan = merged
    ctx.save_json(os.path.join(ctx.plans_dir, pk + ".json"), plan)
    job.set_scene(plan)
    for t, _ in todo:
        item = plan["objects"][t["id"]]
        if t.get("prompt"):       # a prompt given by Unity for this type wins
            item = {"label": item.get("label", t["id"]), "prompt": t["prompt"]}
            plan["objects"][t["id"]] = item
        job.update_obj(t["id"], label=item.get("label", ""), prompt=item.get("prompt", ""))

    if mode == "claude":
        run_claude_shapes(ctx, job, concept, plan, todo)
    else:
        run_flux_trellis(ctx, job, concept, plan, todo)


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
                job.update_obj(t["id"], status="done", seconds=round(secs, 1), warnings=warnings, **meta)
            except (ClaudeError, GenError, Exception) as e:
                job.update_obj(t["id"], status="error", error=f"{type(e).__name__}: {e}")


def run_flux_trellis(ctx, job, concept, plan, todo):
    env = gpu_env(ctx)
    log_path = os.path.join(ctx.logs_dir, job.id + ".log")
    by_index = []
    flux_jobs = []
    for t, k in todo:
        item = plan["objects"][t["id"]]
        text = f"{item.get('label', '')}: {item.get('prompt', '')}. Style: {concept}"
        flux_jobs.append({"prompt": text, "out": os.path.join(ctx.files_dir, k + ".png"), "seed": job.req.get("seed", 0)})
        by_index.append((t, k))
        job.update_obj(t["id"], status="running", stage="image")
    jobs_path = os.path.join(ctx.logs_dir, job.id + "_flux.json")
    ctx.save_json(jobs_path, flux_jobs)
    job.set_message(f"FLUX.2 klein: {len(flux_jobs)} image(s)")
    images_ok = {}

    def on_flux(rec):
        t, k = by_index[rec["index"]]
        if rec.get("ok"):
            images_ok[rec["index"]] = rec["out"]
            job.update_obj(t["id"], stage="mesh", files={"png": k + ".png"})
        else:
            job.update_obj(t["id"], status="error", error="FLUX: " + str(rec.get("error")))

    run_jsonl([ctx.trellis_python, ctx.flux_script, "--jobs", jobs_path], env, os.path.dirname(ctx.flux_script),
              log_path, on_flux)
    if not images_ok:
        for t, _ in by_index:
            if job.obj(t["id"])["status"] != "error":
                job.update_obj(t["id"], status="error", error=f"FLUX produced no image (see logs/{job.id}.log)")
        return

    trellis_jobs, trellis_map = [], []
    for i, png in sorted(images_ok.items()):
        t, k = by_index[i]
        trellis_jobs.append({"image": png, "out": os.path.join(ctx.files_dir, k + ".glb"), "seed": job.req.get("seed", 0)})
        trellis_map.append((t, k))
    jobs_path = os.path.join(ctx.logs_dir, job.id + "_trellis.json")
    ctx.save_json(jobs_path, trellis_jobs)
    job.set_message(f"TRELLIS: {len(trellis_jobs)} mesh(es)")
    seen = set()

    def on_trellis(rec):
        t, k = trellis_map[rec["index"]]
        seen.add(rec["index"])
        if rec.get("ok"):
            item = plan["objects"][t["id"]]
            meta = {"kind": "glb", "label": item.get("label", ""), "prompt": item.get("prompt", ""),
                    "files": {"glb": k + ".glb", "png": k + ".png"}}
            ctx.cache_put(k, meta)
            job.update_obj(t["id"], status="done", stage=None, seconds=rec.get("gen_s"), **meta)
        else:
            job.update_obj(t["id"], status="error", error="TRELLIS: " + str(rec.get("error")))

    run_jsonl([ctx.trellis_python, ctx.trellis_script, "--jobs", jobs_path], env,
              os.path.dirname(ctx.trellis_script), log_path, on_trellis)
    for i, (t, _) in enumerate(trellis_map):
        if i not in seen:
            job.update_obj(t["id"], status="error", error=f"TRELLIS gave no result (see logs/{job.id}.log)")
