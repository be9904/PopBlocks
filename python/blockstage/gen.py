"""Text → 3D shape programs with Claude (through the `claude` CLI, no API key needed).

  # whole scene: layout + one concept sentence → every block gets a role, prompt and shape
  python3 gen.py scene "네온 사이버펑크 스니커즈 드롭 팝업" --name neon_drop

  # one block: regenerate a single block of an existing concept from its own prompt
  python3 gen.py block B02 "유리 진열 케이스, 안에 운동화 3켤레" --concept neon_drop

Results are written to concepts/<name>.json (see SHAPE_SPEC.md) and can be rendered
with render.py or opened in the viewer (python3 build_viewer.py).
"""
import argparse
import json
import time
import os
import re
import subprocess
import sys

import shapes

HERE = os.path.dirname(os.path.abspath(__file__))
SPEC = open(os.path.join(HERE, "SHAPE_SPEC.md"), encoding="utf-8").read()

RULES = """Rules:
- Output ONE JSON object and nothing else (no prose, no markdown fence). Do not use any tools.
- Coordinates are metres in the block's local frame described in the spec. Every part must stay inside the block's footprint and below its max height. Pick a realistic height for the object (do not stretch everything to the max).
- Model the object so it is recognisable from its silhouette: 6-25 parts per block (use `rep` for repeated elements such as slats, shelves, legs, products).
- Parts must touch each other or the floor (nothing floating), and the object should span most of the block's footprint width so the block reads as a stand-in for it.
- Use a coherent palette of 5-7 colours for the whole concept; use "emit" for lights and signs, "metal"/"glass" where natural.
- Rotation field is `rot` (never `r`, which is a radius)."""


def ask_claude(prompt, model=None):
    cmd = ["claude", "-p", "--output-format", "text"]
    if model:
        cmd += ["--model", model]
    t0 = time.time()
    res = subprocess.run(cmd, input=prompt, capture_output=True, text=True, cwd=HERE)
    print(f"  (model call took {time.time() - t0:.0f} s)")
    if res.returncode != 0:
        sys.exit(f"claude CLI failed: {res.stderr.strip() or res.stdout.strip()}")
    text = res.stdout
    m = re.search(r"\{.*\}", text, re.S)
    if not m:
        sys.exit("no JSON in the model output:\n" + text[:500])
    return json.loads(m.group(0))


def block_brief(b):
    w, d, h = b["bounds"]
    role = f', role hint "{b["role"]}"' if b.get("role") else ""
    return (f'{b["id"]}: {b.get("type", "block")} block{role}, footprint w={w} d={d} m, max height {h} m, '
            f'at ({b["pos"][0]}, {b["pos"][1]}), yaw {b["yaw"]}°')


def fix_block(b, obj, problems, concept_prompt, model):
    """Ask again for one block, feeding back the validator's complaints."""
    prompt = f"""{SPEC}

{RULES}

Concept of the whole space: {concept_prompt}
Block {block_brief(b)}
Object to model: {obj.get('label', '')} — {obj.get('prompt', '')}

Your previous shape program had these problems:
{json.dumps(problems, ensure_ascii=False, indent=1)}
Previous parts:
{json.dumps(obj.get('parts'), ensure_ascii=False)}

Return the corrected object as {{"label": ..., "prompt": ..., "parts": [...]}}."""
    return ask_claude(prompt, model)


def validated(b, obj, concept_prompt, model, retries=2):
    for attempt in range(retries + 1):
        problems = shapes.validate(obj.get("parts"), b["bounds"])
        if not problems:
            print(f'  {b["id"]} {obj.get("label", "")}: {len(shapes.expand(obj["parts"]))} parts OK')
            return obj
        if attempt == retries:
            print(f'  {b["id"]}: still has problems after {retries} retries: {problems[:3]}')
            return obj
        print(f'  {b["id"]}: {len(problems)} problem(s), asking for a fix…')
        obj = fix_block(b, obj, problems, concept_prompt, model)
    return obj


def gen_scene(scene, concept_prompt, name, model):
    layout = "\n".join(block_brief(b) for b in scene["blocks"])
    W, D = scene["venue"]["size"]
    prompt = f"""You design temporary interiors (pop-up stores, exhibition booths). Blocks on a board stand in for furniture/objects.
Turn the block layout below into a complete scene for this concept:

CONCEPT: {concept_prompt}

Venue: {W} x {D} m floor, walls on: {', '.join(scene['venue'].get('walls', []))}. Entrance side is -y.
Blocks (all the same cube, or a double = two cubes side by side; only id, type, position and yaw are known):
{layout}

For every block decide what it becomes under this concept. Nothing tells you its function except where it stands
(against a wall, by the entrance, in the centre, next to other blocks) and any role hint, so plan a sensible, varied
programme for the space (counter, displays, shelving, seating, photo spot, signage, greenery ...). Then write a one-line
prompt for each block and model it as a shape program.

{SPEC}

{RULES}

Return exactly:
{{"title": "<2-4 word name of the concept, same language as CONCEPT>",
  "env": {{"floor": "#rrggbb", "wall": "#rrggbb"}},
  "objects": {{"<block id>": {{"label": "<short name>", "prompt": "<one line>", "parts": [...]}}, ... one entry per block}}}}"""
    print(f"asking Claude for the whole scene ({len(scene['blocks'])} blocks)…")
    out = ask_claude(prompt, model)
    concept = {"name": name, "title": out.get("title", name), "prompt": concept_prompt,
               "generator": f"claude CLI ({model or 'default model'})", "env": out["env"], "objects": {}}
    for b in scene["blocks"]:
        obj = out["objects"].get(b["id"])
        if obj is None:
            print(f'  {b["id"]}: missing from the answer, left as a plain block')
            continue
        concept["objects"][b["id"]] = validated(b, obj, concept_prompt, model)
    return concept


def gen_block(scene, concept, block_id, text, model):
    b = next(x for x in scene["blocks"] if x["id"] == block_id)
    palette = sorted({p["c"] for o in concept["objects"].values() for p in o["parts"] if "c" in p})
    prompt = f"""{SPEC}

{RULES}

Concept of the whole space: {concept['prompt']}
Colours already used in this scene (reuse them where it fits): {', '.join(palette)}
Block {block_brief(b)}
Object to model: {text}

Return the object as {{"label": "<short name>", "prompt": "<the request, one line>", "parts": [...]}}."""
    print(f"asking Claude for {block_id}…")
    obj = ask_claude(prompt, model)
    concept["objects"][block_id] = validated(b, obj, concept["prompt"], model)
    return concept


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("scene")
    s.add_argument("prompt")
    s.add_argument("--name", required=True)
    k = sub.add_parser("block")
    k.add_argument("block_id")
    k.add_argument("prompt")
    k.add_argument("--concept", required=True)
    for p in (s, k):
        p.add_argument("--scene", default=os.path.join(HERE, "scene.json"))
        p.add_argument("--model", default=None)
    a = ap.parse_args()
    scene = shapes.load_scene(a.scene)
    os.makedirs(os.path.join(HERE, "concepts"), exist_ok=True)
    if a.cmd == "scene":
        path = os.path.join(HERE, "concepts", a.name + ".json")
        concept = gen_scene(scene, a.prompt, a.name, a.model)
    else:
        path = os.path.join(HERE, "concepts", a.concept + ".json")
        concept = gen_block(scene, shapes.load(path), a.block_id, a.prompt, a.model)
    with open(path, "w", encoding="utf-8") as f:
        json.dump(concept, f, ensure_ascii=False, indent=1)
    print("wrote", os.path.relpath(path, HERE))
