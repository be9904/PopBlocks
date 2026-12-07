#!/usr/bin/env python3
"""Make realistic 3D objects for the blocks and put them into the Unity project (run this on the Unity PC).

  python generate_to_unity.py "cozy warm book popup"
  python generate_to_unity.py "cozy warm book popup" --scenario ../../Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt
  python generate_to_unity.py "spooky moonlit forest popup" --ids R3k3 R10k R47k
  python generate_to_unity.py "test" --mode mock_glb          # no GPU, no key: fake meshes to test the Unity side

Steps:
  1. sends the prompt, the block types and (optionally) the board layout to genserver.py
     (on the GPU machine, reached through an SSH tunnel: ssh -N -L 8765:127.0.0.1:8765 user@gpu-machine)
  2. waits and prints progress: Claude plan -> FLUX photo of the space -> Claude art direction ->
     FLUX object photos -> Claude photo check -> TRELLIS meshes (a few minutes for 8 types)
  3. downloads the .glb meshes, their photos and the concept photo into
     <Unity project>/Assets/Generated/<name>/ and writes manifest.json there
Then in Unity: menu PopBlocks > Generated Objects... > "Make prefabs + apply to spawner".

Standard library only.
"""
import argparse
import datetime
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request

HERE = os.path.dirname(os.path.abspath(__file__))
DEFAULT_UNITY = os.path.normpath(os.path.join(HERE, "..", ".."))   # python/genserver -> project root

# Block id -> what it stands for (the prompt scene's roles). R6k8 / R15k replaced R1k / R2k2 on the
# board, so both spellings are listed.
ROLES = {"R6k8": "counter", "R1k": "counter", "R15k": "plant", "R2k2": "plant", "R3k3": "lamp", "R4k7": "shelf",
         "R10k": "display figure", "R22k": "display table", "R47k": "seating", "R100k": "photo spot"}
FINAL_IDS = ["R3k3", "R4k7", "R6k8", "R10k", "R15k", "R22k", "R47k", "R100k"]


def slug(text, n=32):
    """ASCII file-name part ("" if the text has no ASCII letters or digits, e.g. a Korean title)."""
    return re.sub(r"[^A-Za-z0-9]+", "_", text or "").strip("_").lower()[:n]


def call(url, body=None, timeout=30):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"},
                                 method="POST" if data else "GET")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        sys.exit(f"server error {e.code}: {e.read().decode('utf-8', 'replace')}")
    except urllib.error.URLError as e:
        sys.exit(f"cannot reach {url} ({e.reason}). Is genserver.py running and the SSH tunnel open?")


def download(url, path):
    with urllib.request.urlopen(url, timeout=120) as r, open(path, "wb") as f:
        f.write(r.read())


def board_from_scenario(path):
    """Final board of a scenario file (JSON lines, # comments): {(row, col): id}."""
    board = {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#"):
                continue
            try:
                m = json.loads(line)
            except json.JSONDecodeError:
                continue
            t = m.get("type")
            if t == "place" and m.get("id"):
                board[(m["row"], m["col"])] = m["id"]
            elif t in ("remove", "unknown"):
                board.pop((m.get("row"), m.get("col")), None)
            elif t == "state" and isinstance(m.get("cells"), list):
                cols = m.get("cols", 4)
                board = {(i // cols, i % cols): c for i, c in enumerate(m["cells"]) if c and c != "?"}
    return board


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("prompt")
    ap.add_argument("--server", default="http://127.0.0.1:8765")
    ap.add_argument("--mode", default="photoreal", help="photoreal (default), mock_glb, claude, mock")
    ap.add_argument("--unity", default=DEFAULT_UNITY, help="Unity project folder (default: this repository)")
    ap.add_argument("--name", default=None, help="folder name under Assets/Generated (default: from the prompt)")
    ap.add_argument("--scenario", default=None, help="scenario .txt: use its final board as the layout")
    ap.add_argument("--blocks", nargs="*", default=None, help="layout as ID@RrCc, e.g. R10k@R1C3")
    ap.add_argument("--ids", nargs="*", default=None, help="block types to make (default: the board's, else the final 8)")
    ap.add_argument("--cell-size", type=float, default=0.6, help="one cell in metres (BlockBoardArea.cellWorldSize)")
    ap.add_argument("--max-height", type=float, default=2.4)
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--no-cache", action="store_true", help="make everything again even if the server has it")
    a = ap.parse_args()
    s = a.server.rstrip("/")

    assets = os.path.join(a.unity, "Assets")
    if not os.path.isdir(assets):
        sys.exit(f"not a Unity project (no Assets folder): {a.unity}")

    board = {}
    if a.scenario:
        board = board_from_scenario(a.scenario)
    for item in a.blocks or []:
        m = re.match(r"^([^@]+)@R(\d+)C(\d+)$", item)
        if not m:
            sys.exit(f"bad block {item!r}; use ID@RrCc like R10k@R1C3")
        board[(int(m.group(2)) - 1, int(m.group(3)) - 1)] = m.group(1)
    ids = a.ids or list(dict.fromkeys(board.values())) or FINAL_IDS
    blocks = [{"row": r, "col": c, "id": i} for (r, c), i in sorted(board.items())]

    health = call(s + "/health")
    modes = health.get("modes", {})
    canon = "photoreal" if a.mode == "flux_trellis" else a.mode
    if canon in modes and not modes[canon]["ok"]:
        print(f"warning: the server says mode {canon} is off: {modes[canon]['info']}")
    body = {"prompt": a.prompt, "mode": a.mode, "rows": 6, "cols": 4, "cell_size": a.cell_size,
            "max_height": a.max_height, "blocks": blocks, "seed": a.seed, "no_cache": a.no_cache,
            "types": [{"id": i, "role": ROLES.get(i, "")} for i in ids]}
    job = call(s + "/jobs", body)
    print(f"job {job['job_id']} ({job['mode']}): {', '.join(ids)}")

    t0 = time.time()
    last_msg, shown = None, {}
    while True:
        job = call(f"{s}/jobs/{job['job_id']}")
        if job.get("message") != last_msg:
            last_msg = job.get("message")
            print(f"[{time.time() - t0:5.0f} s] {last_msg}")
        for o in job["objects"]:
            state = (o["status"], o.get("stage"))
            if shown.get(o["id"]) != state:
                shown[o["id"]] = state
                info = o.get("error") or o.get("label") or ""
                print(f"          {o['id']:<6} {o['status']}{' (' + o['stage'] + ')' if o.get('stage') else ''}  {info}"
                      + ("  [cache]" if o.get("cached") else ""))
        if job["status"] in ("done", "error"):
            break
        time.sleep(2)
    for n in job.get("notes") or []:
        print("  note:", n)
    if job["status"] == "error" and not any(o["status"] == "done" for o in job["objects"]):
        sys.exit("generation failed: " + str(job.get("error")))

    name = a.name or slug(job.get("title")) or slug(a.prompt) or "set_" + job["job_id"]
    dest = os.path.join(assets, "Generated", name)
    os.makedirs(dest, exist_ok=True)
    manifest = {"version": 1, "prompt": a.prompt, "title": job.get("title"), "mode": job["mode"], "job_id": job["job_id"],
                "created": datetime.datetime.now().isoformat(timespec="seconds"), "cell_size": a.cell_size,
                "max_height": a.max_height, "env": job.get("env"), "scene_description": job.get("scene_description"),
                "concept_image": "", "objects": []}
    urls = job.get("scene_urls") or {}
    if urls.get("concept_png"):
        download(urls["concept_png"], os.path.join(dest, "concept.png"))
        manifest["concept_image"] = "concept.png"
    for o in job["objects"]:
        if o["status"] != "done" or "glb" not in o.get("urls", {}):
            print(f"skip {o['id']}: {o['status']} {o.get('error') or '(no mesh)'}")
            continue
        base = f"{o['id']}_{slug(o.get('label'), 24) or 'object'}"
        download(o["urls"]["glb"], os.path.join(dest, base + ".glb"))
        image = ""
        if "png" in o["urls"]:
            image = base + ".png"
            download(o["urls"]["png"], os.path.join(dest, image))
        manifest["objects"].append({"id": o["id"], "role": o.get("role", ""), "label": o.get("label", ""),
                                    "glb": base + ".glb", "image": image, "height_m": o.get("height_m") or 0,
                                    "prompt": o.get("prompt", ""), "image_prompt": o.get("image_prompt", "")})
    with open(os.path.join(dest, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, ensure_ascii=False, indent=1)
    print(f"\n{len(manifest['objects'])} object(s) -> {dest}")
    print("Unity: switch to the editor (it imports the files), then PopBlocks > Generated Objects... > "
          "'Make prefabs + apply to spawner'.")
    return 0 if manifest["objects"] else 1


if __name__ == "__main__":
    sys.exit(main())
