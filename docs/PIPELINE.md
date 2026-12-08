# AI generation pipeline: prompt → 3D objects in Unity

**TL;DR**

- Unity sends the prompt and the current board to a small Python server (`python/genserver/genserver.py`). The server runs the AI models and returns one object file per **block type** (for example `R1k`). Unity builds or loads each object and shows it on every cell that holds that block.
- **Realistic objects, `photoreal` (GPU machine + Claude API key):** Claude plans the space, FLUX.2 klein draws a photo of the whole space, Claude looks at that photo and writes one product-photo prompt per object, FLUX.2 klein draws each object alone, Claude checks the pictures, and TRELLIS turns each picture into a textured `.glb`. `generate_to_unity.py` puts the meshes into `Assets/Generated/<name>/` and the **PopBlocks > Generated Objects...** window makes prefabs for the spawner (section 4).
- **`claude`:** Claude API shape programs (boxes, cylinders, spheres, tori in solid colours). No GPU. Unity builds the mesh itself.
- **Start with `mock`:** fake objects arrive instantly with no API key and no GPU. Run `python genserver.py --mock`, add `GenerationClient` + `GenerationDebugPanel`, press Play, then Generate.
- To keep generated objects as project assets, run `python/genserver/to_unity.py`. It writes `.obj` + `.mtl` files (imported with no package) and `.glb` files (need glTFast).

## 1. How it fits together

```
 board / scenario file / UI                 PC or GPU machine
 ─────────────────────────                  ──────────────────────────────────────────────
 BlockBoardReceiver.PromptReceived          python/genserver/genserver.py  (HTTP :8765)
            │                                 │  claude:       Claude API plan → shape programs
            ▼                                 │                (blockstage SHAPE_SPEC + validator)
 GenerationClient ── POST /jobs ────────────► │  photoreal: Claude plan → FLUX.2 klein photos  
            │      (prompt, board, roles)     │                → TRELLIS image→3D → .glb
            │ ◄──── GET /jobs/<id> (poll) ─── │  mock / mock_glb: instant fake objects
            │ ◄──── GET /files/<name> ─────── │  cache: same prompt + type → no new generation
            ▼
 GenShapeBuilder (.json)  or  GlbObjectLoader (.glb, glTFast)
            ▼
 hidden template per block type  ──►  BlockBoardSpawner.SetGeneratedPrefab(id, template)
                                      every cell with that id shows a copy, now and later
```

**One object per block type, not per cell.** The resistor id is the block's type (placeholder meanings: `R1k` house, `R2k2` tree, ... see `docs/SCENARIOS.md`). After a prompt, moving blocks around needs no new generation. If a type that has no object yet is placed after the prompt, `GenerationClient` asks for just that type, in the same style (`style_of`).

## 2. Modes

| Mode | Needs | Output | Typical time (estimate) |
|---|---|---|---|
| `claude` (main) | Claude API key (`ANTHROPIC_API_KEY`), internet | shape program `.json` + same mesh as `.glb` | about 20 to 60 s per scene, objects arrive one by one (not measured with the API yet) |
| `photoreal` (also accepted: `flux_trellis`) | Linux + NVIDIA GPU (about 19 GB), FLUX / TRELLIS packages from `setup_trellis.sh`, Claude API key (without it: template prompts, no art direction or photo check) | textured `.glb` + object photo + concept photo of the space | about 5 to 7 min for 8 types (estimate from the blockstage benchmark: TRELLIS 14 to 38 s per object, FLUX about 1 s per image, plus model loading and Claude calls) |
| `layout` (also accepted: `flux_layout`) | Linux + NVIDIA GPU, FLUX / TRELLIS packages from `setup_trellis.sh`; Claude key optional (without it the labels come from the block roles) | textured `.glb` per block type, plus `layout` (the board drawn as a gray board with one coloured box per block) and `scene` (FLUX photo of the space made from that drawing) in `scene_files` | not measured yet; about 1 scene photo + 1 picture per type (FLUX) + TRELLIS per type. See `python/genserver/layout_scene.py`; `python3 layout_scene.py --demo` draws an example layout without a GPU |
| `mock` | nothing | shape program `.json` + `.glb` | 1 s per object (`--mock-delay`) |
| `mock_glb` | glTFast in Unity | `.glb` sized like TRELLIS output | 1 s per object |

Model: `claude-sonnet-5-5` by default (fast, good at shape programs). Use `--model claude-opus-5-5` for higher quality and `--effort low|medium|high` to trade speed for care. Cost depends on the scene. A rough estimate for 8 block types with Sonnet 5.5 is a few tens of cents (not measured). The server prints the token usage of every job (`usage` in the job JSON).

## 3. Quick start (mock, no key, no GPU)

1. `cd python/genserver` then `python genserver.py --mock`. It prints `PopBlocks genserver on http://127.0.0.1:8765`. Python 3.8+ with the standard library only.
2. Optional check without Unity: `python test_client.py "cozy warm book popup"`.
3. Unity: on the object that has `BlockBoardArea` + `BlockBoardSpawner` (`BoardArea`), add **GenerationClient** and **GenerationDebugPanel**. Set `Mode` to `mock`. Receiver and spawner are found automatically.
4. Press Play. With `BlockBoardReplay` running a scenario, the scenario's `prompt` line starts generation by itself. Or type a prompt in the panel and press **Generate** (F2 hides the panel). With an empty board it generates every type in `Roles`.
5. You should see the cubes on the cells replaced by small houses, trees, lamps and so on. Every mock object has a dark "front marker" (door, plate) on its front. It must face **you** (Unity −Z, toward row R1). If it faces away, tell Junghoon.

## 4. Real generation

### Claude API (main)

1. Get an API key at https://platform.claude.com (Junghoon's account). Never commit it.
2. Windows: `setx ANTHROPIC_API_KEY "sk-ant-..."`, then open a new terminal. macOS/Linux: `export ANTHROPIC_API_KEY=sk-ant-...`. Or put it in `python/genserver/api_key.txt` (git-ignored) and start with `--api-key-file api_key.txt`.
3. `python genserver.py` and check that the start-up lines say `mode claude OK`.
4. In Unity set `Mode` to `claude`.

Without an API key, `--claude-backend cli` uses the logged-in `claude` command instead, the same way `blockstage/gen.py` does (no images: photoreal then skips the art direction and the photo check).

### Realistic objects into the Unity project (`photoreal`)

1. **GPU machine** (Linux; FLUX / TRELLIS packages installed with `python/blockstage/models/setup_trellis.sh`, which installs straight into the current Python, for example inside a Docker container; see `python/blockstage/README.md`): `export ANTHROPIC_API_KEY=...`, then in `python/genserver` run `python3 genserver.py --gpu 0` (inside `tmux` so it keeps running). `mode photoreal OK` should appear.
2. **Unity PC:** open a tunnel and leave it open: `ssh -N -L 8765:127.0.0.1:8765 user@gpu-machine`.
3. **Unity PC:** in `python/genserver` run
   `python generate_to_unity.py "cozy warm book popup" --scenario ../../Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt`.
   It prints each step and writes `Assets/Generated/<name>/` (one `.glb` and photo per block type, `concept.png`, `manifest.json`).
   Without `--scenario` it makes the final 8 block types. `--mode mock_glb` makes fake meshes with no GPU and no key, to test the Unity side.
4. **Unity:** install **glTFast** (Package Manager → + → Add package by name → `com.unity.cloud.gltfast`) so `.glb` files import as models.
5. **Unity:** open a scene with a `BlockBoardSpawner` (for example **PopBlocks > Open Offline Demo Scene**), then **PopBlocks > Generated Objects...**, pick the set, press **Make prefabs + apply to spawner**, save the scene, press Play.
   Each object is turned by `Yaw` (default 180: glTF models face +Z, the board's front is −Z), scaled to the real height Claude planned but never wider than `Footprint fill` × cell, and saved as `Assets/Generated/<name>/Prefabs/<id>.prefab`. Old and new ids are mapped both ways (R1k ↔ R6k8, R2k2 ↔ R15k) because the scenario files still use the old ones.
6. **Look:** for a less "model-like" picture use URP post-processing on the camera with a Global Volume (Tonemapping ACES, a little Bloom), Screen Space Ambient Occlusion on the URP renderer, soft shadows, and environment lighting from a skybox or HDRI. The meshes carry baked colour textures from TRELLIS, so do not override their materials with solid colours.

## 5. HTTP protocol (version 1)

`POST /jobs` (what `GenerationClient` sends):

```json
{
  "prompt": "cozy warm book popup",
  "mode": "claude",
  "rows": 6, "cols": 4,
  "cell_size": 0.6,
  "max_height": 1.8,
  "blocks": [{"row": 0, "col": 0, "id": "R1k"}, {"row": 2, "col": 1, "id": "R2k2"}],
  "types":  [{"id": "R1k", "role": "house"}, {"id": "R2k2", "role": "tree"}],
  "style_of": "j0003",
  "model": "claude-opus-5-5",
  "no_cache": false
}
```

- `blocks` is the current board, used as context: "the tree stands at the back". `types` is what to make, with optional `role` and `prompt` per type. Without `types`, every id in `blocks` is made.
- `style_of` (optional) reuses the title, colours and palette of an earlier job. `model`, `seed` and `no_cache` are optional.

`GET /jobs/<id>`. Poll this about once a second:

```json
{
  "job_id": "j0004", "status": "running", "mode": "claude", "prompt": "cozy warm book popup",
  "title": "Book Nook", "env": {"floor": "#f2e3c6", "wall": "#8b5a2b"},
  "message": "modelling 2 object(s) with Claude", "progress": {"done": 1, "total": 2},
  "objects": [
    {"id": "R1k", "role": "house", "cells": ["R1C1"], "status": "done", "kind": "shape",
     "label": "storybook cottage", "prompt": "...", "cached": false, "seconds": 14.2, "warnings": [],
     "files": {"json": "3f2a9c.json", "glb": "3f2a9c.glb"},
     "urls":  {"json": "http://127.0.0.1:8765/files/3f2a9c.json", "glb": "http://127.0.0.1:8765/files/3f2a9c.glb"}},
    {"id": "R2k2", "status": "running", "stage": null, "kind": null, "files": {}, "urls": {}}
  ],
  "usage": null, "elapsed_s": 18.4
}
```

- Job `status`: `queued`, `running`, `done` or `error`. Object `status`: `pending`, `running`, `done` or `error` (with `error` text). `stage` (photoreal only) is `image` or `mesh`. Objects also carry `height_m` (planned real height) and, in photoreal, `image_prompt`. The job carries `scene_urls.concept_png` / `concept_jpg` (photo of the space), `scene_description` and `notes` (skipped steps, redrawn photos).
- `kind` is `shape` (build from `urls.json`) or `glb` (load `urls.glb`). A job is `done` even if some objects failed. Check each object.
- Other endpoints: `GET /health` lists which modes work, `GET /jobs` lists recent jobs, `GET /files/<name>` returns a file.

Shape program file (`kind: "shape"`): `{"label": "...", "prompt": "...", "parts": [...]}`, as in `python/blockstage/SHAPE_SPEC.md`.

## 6. Coordinates

| | x | y | z | origin | front |
|---|---|---|---|---|---|
| shape program | right | back (away from the person) | up | footprint centre on the floor | −y |
| Unity (GenShapeBuilder) | X = x | Y = z | Z = y | same point = template pivot | −Z, toward row R1 |
| `.glb` written by the server | X = x | Y = z | Z = −y | same | +Z (glTF convention) |

- The template pivot is the footprint centre on the floor, so `BlockBoardSpawner` puts it at `CellToLocal(row, col)` with no offset.
- Objects are made in metres for `cell_size` = the spawner's `cellSize`, so the scale is 1.
- GLB meshes (TRELLIS) have no reliable size or front. `GlbObjectLoader.WrapAndFit` turns them by `Glb Yaw Degrees` (default 180, because glTF assets face +Z), scales them to fit `Glb Fill` × cell and `Max Height`, centres them, and puts them on the floor. TRELLIS's front direction is **not verified**. Adjust `Glb Yaw Degrees` if objects face away.

## 7. Unity scripts (`Assets/Scripts/Generation/`)

| Script | What it does |
|---|---|
| `GenerationClient.cs` | Talks to the server, keeps one hidden template per block type, calls `spawner.SetGeneratedPrefab`. Public API: `Generate(prompt)`, `GenerateTypes(ids)`, `ClearGenerated()`, `GetTemplate(id)`. Events: `Started`, `ObjectReady(id, template)`, `Finished(jobId)`, `Failed(message)`. State: `Status`, `Title`, `FloorColor`, `WallColor`, `Objects` |
| `GenShapeBuilder.cs` | Shape program JSON → one Mesh with one submesh per colour/material. `ShapeMaterials` clones the Inspector materials (matte, metal, glass, emit) or creates URP Lit ones |
| `GlbObjectLoader.cs` | `.glb` → GameObject with glTFast, found by reflection (the project compiles without it); `WrapAndFit` |
| `PopJson.cs` | Small JSON reader/writer (shape programs have optional fields that JsonUtility cannot read) |
| `GenerationDebugPanel.cs` | On-screen prompt box, mode buttons and per-object status (Editor / desktop) |

`BlockBoardSpawner.cs` gained `SetGeneratedPrefab(id, template)`, `ClearGeneratedPrefabs()` and `RespawnType(id)`. Generated objects win over the `prefabs` list.

GenerationClient Inspector notes:

- `Roles`: the meaning of each block id, sent to the AI as a hint. Change it when the team decides.
- `Max Height`: the tallest object the AI may make, in metres.
- `Cell Size Override`: leave it at 0 to use the spawner's cell size.
- Material slots are optional. For good glass, assign a Transparent URP Lit material.
- `Floor Renderer` (optional) gets the scene's floor colour.

## 8. Keeping objects as assets: `to_unity.py`

```
cd python/genserver
python to_unity.py job j0004 --dest ../../Assets/Generated/cozy_book        # all objects of a job
python to_unity.py files out/files/3f2a9c.json --dest ../../Assets/Generated/test
python to_unity.py concept ../blockstage/concepts/tea_house.json --dest ../../Assets/Generated/tea_house
```

- `.obj` + `.mtl`: Unity imports these with no package. Colours come from the MTL. Whether Unity applies the MTL colours automatically was not checked in the Editor.
- `.glb`: needs glTFast in Unity. Converting TRELLIS `.glb` to `.obj` needs `pip install trimesh numpy`.
- A `manifest.json` (id, label, prompt, files) is written next to the files. Drag the imported models into `BlockBoardSpawner.prefabs` to use them without the server.

## 9. Troubleshooting

| Symptom | Check |
|---|---|
| "server not reachable" | Is `genserver.py` running? Is `Server Url` right? A headset needs the PC's LAN IP, the server started with `--host 0.0.0.0`, and the Windows Firewall allowing Python |
| "Insecure connection not allowed" | Plain `http://` to an address other than localhost: Player Settings → Other Settings → **Allow downloads over HTTP** = Always allowed (or Development builds only) |
| `mode claude off: no API key` | The `ANTHROPIC_API_KEY` set in another terminal is not seen. Open a new terminal after `setx` |
| "Claude API 401" | Wrong or revoked key |
| Objects arrive but are pink | The material slots are empty and the URP Lit shader was not found. Assign URP Lit materials to the slots |
| GLB objects fail with "install glTFast" | Install `com.unity.cloud.gltfast` |
| GLB works in the Editor, empty in a Quest build | IL2CPP stripping. Add `Assets/link.xml`: `<linker><assembly fullname="glTFast" preserve="all"/></linker>` |
| Same objects every time | Cache: same prompt + type + size gives the stored result. Send `no_cache: true` or delete `python/genserver/out/` |
| Logs | Server console. FLUX/TRELLIS output goes to `python/genserver/out/logs/<job>.log` |

## 10. Tested and not tested

- Tested:
  - The server in all four modes. Claude mode ran against a fake Messages API: thinking blocks, a 529 retry, the blockstage fix loop and a broken answer. photoreal ran with fake FLUX/TRELLIS scripts and the fake API: concept photo, art direction with the photo attached, photo check with a redraw, template prompts without Claude, and `generate_to_unity.py` writing a set.
  - The cache and follow-up jobs with `style_of`.
  - The Unity scripts against stub Unity classes (C# 7.2): the mesh builder matches the Python mesher on 22 objects, triangle winding was checked by signed volume, and fitting math was checked. `GenerationClient` ran a full prompt → job → objects → spawner → new-type follow-up flow against the real server.
  - Exported `.glb` files load in trimesh.
- **Not tested yet:**
  - The real Claude API (no key here) and real FLUX/TRELLIS (no GPU here).
  - The scripts inside the Unity Editor, glTFast loading (written against glTFast 6.x docs, through reflection), and URP material setup from code.
  - Unity's OBJ/MTL import, and which way TRELLIS meshes face.
