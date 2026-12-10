# AI generation pipeline: prompt → 3D objects in Unity

**TL;DR**

- Unity sends the prompt and the current board to a small Python server (`python/genserver/genserver.py`). The server runs the AI models and returns one object file per **block type** (for example `R1k`). Unity builds or loads each object and shows it on every cell that holds that block.
- **Realistic objects, `photoreal` (GPU machine + Claude API key):** Claude plans the space, FLUX.2 klein draws a photo of the whole space, Claude looks at that photo and writes one product-photo prompt per object, FLUX.2 klein draws each object alone, Claude checks the pictures, and TRELLIS turns each picture into a textured `.glb`. `generate_to_unity.py` puts the meshes into `Assets/Generated/<name>/` and the **PopBlocks > Generated Objects...** window makes prefabs for the spawner (section 4).
- **`claude`:** Claude API shape programs (boxes, cylinders, spheres, tori in solid colours). No GPU. Unity builds the mesh itself.
- **Start with `mock`:** fake objects arrive instantly with no API key and no GPU. Run `python genserver.py --mock`, add `GenerationClient` + `GenerationDebugPanel`, press Play, then Generate.
- **Run folders and FBX:** the server keeps everything of a request in `python/genserver/out/runs/<prompt>__<n>blocks-<layout code>/` (one folder per prompt + board layout): the layout drawing, scene photo, crops, object pictures, `.glb` and `.fbx`, all named `<message id>_...`. Unity saves every `.glb` it receives in `Assets/Generated/Runs/<same folder name>/` (glTFast imports it with its textures) and makes the object from that asset. Optional: with Blender on the server, the `.glb` files are turned into `.fbx` and only those are sent (see section 4b).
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
| `layout` (also accepted: `flux_layout`) | Linux + NVIDIA GPU, FLUX / TRELLIS packages from `setup_trellis.sh`; Claude key optional (without it the object list comes from a template list per kind of space) | textured `.glb` per block type, plus `layout` (the board drawn as a gray board, the two room walls right behind C1 and R6, and one coloured box per block; all boxes the same size, they only mark where objects stand), and `env` floor / wall colours measured in the photo (Unity paints its room with them) and `scene` (FLUX photo of the space made from that drawing) in `scene_files` | not measured yet; about 1 scene photo + 1 picture per type (FLUX) + TRELLIS per type. See `python/genserver/layout_scene.py`; `python3 layout_scene.py --demo` draws an example layout without a GPU |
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

1. **GPU machine** (Linux; FLUX / TRELLIS packages installed with `python/blockstage/models/setup_trellis.sh`, which installs straight into the current Python, for example inside a Docker container; see `python/blockstage/README.md`): `export ANTHROPIC_API_KEY=...`, then in `python/genserver` run `python3 genserver.py --gpu 0` (inside `tmux` so it keeps running). `mode photoreal OK` should appear. `--gpu N` picks the GPU by the number `nvidia-smi` shows (or its UUID); `python3 genserver.py --list-gpus` lists them with their memory use, and the startup line names the GPU in use (with a warning when other processes already use more than half of its memory).
2. **Unity PC:** open a tunnel and leave it open: `ssh -N -L 8765:127.0.0.1:8765 user@gpu-machine`.
3. **Unity PC:** in `python/genserver` run
   `python generate_to_unity.py "cozy warm book popup" --scenario ../../Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt`.
   It prints each step and writes `Assets/Generated/<name>/` (one `.glb` and photo per block type, `concept.png`, `manifest.json`).
   Without `--scenario` it makes the final 8 block types. `--mode mock_glb` makes fake meshes with no GPU and no key, to test the Unity side.
4. **Unity:** install **glTFast** (Package Manager → + → Add package by name → `com.unity.cloud.gltfast`) so `.glb` files import as models.
5. **Unity:** open a scene with a `BlockBoardSpawner` (for example **PopBlocks > Open Offline Demo Scene**), then **PopBlocks > Generated Objects...**, pick the set, press **Make prefabs + apply to spawner**, save the scene, press Play.
   Each object is turned by `Yaw` (default 180: glTF models face +Z, the board's front is −Z), scaled to the real height Claude planned but never wider than `Footprint fill` × cell, and saved as `Assets/Generated/<name>/Prefabs/<id>.prefab`. Old and new ids are mapped both ways (R1k ↔ R6k8, R2k2 ↔ R15k) because the scenario files still use the old ones.
6. **Look:** for a less "model-like" picture use URP post-processing on the camera with a Global Volume (Tonemapping ACES, a little Bloom), Screen Space Ambient Occlusion on the URP renderer, soft shadows, and environment lighting from a skybox or HDRI. The meshes carry baked colour textures from TRELLIS, so do not override their materials with solid colours.

### Object list first (layout, photoreal, claude)

1. **List:** one Claude call gets the concept and the number of block types to make (N) and lists exactly N different objects or pieces of furniture that this kind of space needs, most important first, from the prompt alone. Each item has a label, a one-line description, a real height and the place it belongs: `back wall`, `left wall`, `corner` (back-left), `middle`, `entrance` or `anywhere`. The same call gives the title, floor / wall colours, palette and scene description. The blocks' role hints are not used. Without Claude the list comes from `TEMPLATE_LISTS` (clothing store, book shop, cafe, forest / garden, or a general store).
2. **Placement:** `assign_items` puts every item on one block type by where the block stands (first cell; the walls are behind C1 and R6, R1 is the entrance): matching places first, more important items first.
3. **Generation:** the layout drawing, the FLUX scene photo, the object pictures and TRELLIS (or Claude's shape programs) all use that list.

The list is in the server log (`object list (N): R1k (R6C1, corner) <- neon fitting booth [belongs: corner]`), in Unity's Console (`[Generation] server ...: object list: R1k = ...`) and in `out/runs/<run>/<message id>_objects.json`. Caching: the list is stored per prompt + N (`out/plans/list_*.json`), so moving blocks re-places the same items without asking Claude again; the placement per prompt + board (`out/plans/<key>.json`); objects per item (photoreal reuses an object wherever its item goes; layout makes them again when the board changes, because they are cut out of the scene photo). Blocks of the same type share one item, so N is the number of different block types. A later type (follow-up, `style_of`) gets new items that the space does not have yet. `--plan roles` brings back the older plan (one object per block type from its role hint). The list call uses `--list-model` (default `sonnet`; short names `sonnet` / `opus` / `haiku` become the full model id for the API and stay as they are for `--claude-backend cli`); `--model` is for the other calls. Each call prints the model it used (`(Claude call, sonnet, took 6 s)`).

### 4a. Layout mode: walls and room colours

- The layout drawing has the store's two walls right behind column C1 and row R6 (beige, 3 m). FLUX is asked to keep them and give them a finish that suits the style.
- Blocks are drawn as flat coloured squares on the floor (default). The prompt says "Replace every coloured square with its object, standing directly on the floor exactly where the square is" and then describes the arrangement block by block, as seen from the entrance, e.g. "the yellow square in the middle, left, against the left wall becomes a floor lamp (about 1.6 m tall)" (`place_words` and `arrangement_text` in `layout_scene.py`). With cubes (`--layout-marker cube`, the first version) FLUX.2 klein kept the cubes as plinths and put small objects on top (seen on Dec 9). To compare both on the GPU: `CUDA_VISIBLE_DEVICES=0 python3 layout_scene.py --compare --prompt "cozy book cafe" --out cmp` writes `cmp/compare.png` (one column per marker style, two seeds) and the prompts used.
- After the scene photo, `layout_scene.py` measures the floor colour (median over points on empty cells) and the wall colour (points on both walls), skipping the space of every block. They go to Unity as `env` `{"floor": "#rrggbb", "wall": "#rrggbb"}` and are kept in `out/runs/<run>/env.json`, so a later request with the same prompt and layout (all objects from the cache) gets the same colours. `python3 layout_scene.py --demo` draws the measuring points (green: floor, blue: wall) in `demo_crops.png`.
- Unity: `GenerationClient.SceneColorsChanged` → `PopBlocksRoom` paints its floor and walls (Play mode only, material assets unchanged; **Clear objects** gives the room its own colours back). `PopBlocksRoom > Walls At Board` (default on) puts the left wall right behind C1 and the back wall right behind R6, like the drawing.
- Other modes get `env` from the plan (Claude, or keyword colours without Claude).
- Objects only, never people (all modes that plan: layout, photoreal, claude). The object-list prompt forbids people, characters, mannequins, dress forms, statues or busts of people, dolls, figurines and humanoid robots. As a safety net, items whose label or prompt still names one are left out of the list (`left out of the object list ...` in the log) and filled from the template list, `pipeline.drop_people` turns a person in an older saved plan into a typical object of the concept that the plan does not have yet, and a stored object that is a person is made again. Words after "no" / "without" are ignored. The FLUX scene and object prompts say "no people or human figures".

### 4b. Run folders and FBX delivery

- **Server folder:** `out/runs/<run>/`, where `<run>` is the prompt as a folder name plus the board layout, e.g. `cozy-coffee-shop__4blocks-967885` (`967885` = a short code of which block sits on which cell; the same prompt on a different layout gets a new folder). Change the place with `--runs-out <dir>`. Files are named after the message id Unity sends (`p1208-213405`): `<id>_layout.png`, `<id>_scene.png`, `<id>_crop_<type>.png`, `<id>_object_<type>.png`, `<id>_<type>.glb`, `<id>_<type>.fbx`, `<id>_info.json`.
- **FBX:** objects of a request stay `running` (`stage: "fbx"`) until all of them are finished. Then every new `.glb` is converted and the objects turn `done` with `kind: "fbx"` and only `files.fbx`. The converter is found in this order: `--blender <path>` (a Blender program, a Python with the `bpy` module, or `assimp`), `blender` on PATH, `bpy` in the server's own Python. assimp is used only when named. Blender runs `glb_to_fbx.py` once for all files (textures embedded, Y up, front +Z like the `.glb`); assimp runs `assimp export <in>.glb <out>.fbx -ffbx` per file. Without a converter, with `--no-fbx`, or if a conversion fails, the `.glb` / `.json` is sent as before (the server prints a note).
- **Recommended for now: no FBX.** Start the server with `--no-fbx`: it sends the `.glb` files, and Unity (with glTFast, `com.unity.cloud.gltfast`) saves and imports them with their textures. `GenerationClient > Save In Project` off loads them directly instead, as a built player does.
- assimp (`--blender assimp`) is **not recommended**: with a TRELLIS-style `.glb` (trimesh, PBR base colour texture) assimp 5.3.1 embeds the picture but the material points to a texture named `*0` that does not match it, so the object shows plain colours (objects looked untextured in Unity; Blender cannot connect it either).
- Installing Blender on the server, option 1: the Linux build from blender.org. It needs no particular Python and does not touch the FLUX / TRELLIS packages. Take the newest 4.5 LTS from https://www.blender.org/download/lts/4-5/ (4.5.11 below):
  ```bash
  cd ~ && wget https://download.blender.org/release/Blender4.5/blender-4.5.11-linux-x64.tar.xz
  tar xf blender-4.5.11-linux-x64.tar.xz
  ~/blender-4.5.11-linux-x64/blender -b --version      # must print the version
  python3 genserver.py --gpu 0 --host 0.0.0.0 --blender ~/blender-4.5.11-linux-x64/blender
  ```
  If `blender -b --version` fails with `error while loading shared libraries`, install the missing library, for example `apt-get install -y libx11-6 libxi6 libxxf86vm1 libxfixes3 libxrender1 libxkbcommon0 libsm6 libgl1 libegl1` (the exact list depends on the image).
- Option 2: Blender as a Python module (`bpy`). PyPI has Linux wheels only for Python 3.11 (bpy up to 5.0) and 3.13 (bpy 5.1 and newer). bpy 4.5 requires `numpy<2`, so installing it into the FLUX / TRELLIS Python can downgrade numpy there; use a separate Python, for example `uv venv --python 3.11 ~/bpyenv && uv pip install --python ~/bpyenv/bin/python bpy==4.5.17`, then `--blender ~/bpyenv/bin/python`.
- `glb_to_fbx.py` was tested with bpy 4.2.0 and 4.5.17 (Python module). The Blender program itself (option 1) runs the same code but was not run here.
- The startup lines show `FBX: blender ...` or `FBX: python ...` when Blender was found. A Blender program is not started at server start, so a missing library only shows up at the first conversion (the server then sends `.glb` and prints a note).
- **Unity:** `GenerationClient` saves each `.glb` / `.fbx` in `Save Folder` (default `Assets/Generated/Runs`)`/<run>/`, imports it with the AssetDatabase and makes the object from that asset (Unity Editor, also in Play mode). A built player (Quest) loads `.glb` files directly with glTFast and cannot load `.fbx`. `GeneratedObjectInfo.assetPath` shows where each object was saved. `Fbx Yaw Degrees` turns FBX models like `Glb Yaw Degrees` turns glTF ones.
- The saved `.fbx` files are tracked by Git LFS (`.gitattributes`). Add `Assets/Generated/Runs/` to `.gitignore` if test runs should not be committed.

### 4c. TRELLIS.2 instead of TRELLIS v1 (optional)

`python/blockstage/models/run_trellis2.py` runs Microsoft TRELLIS.2-4B (image to 3D). It is separate from `run_trellis.py`: its own checkout (`models/TRELLIS.2`), its own setup script, the same command line and the same JSON lines. genserver switches with one flag, and leaving the flag out goes back to TRELLIS v1.

- **Not tested on the RTX 5090 yet.** Back up the working container first, on the host: `docker commit <container> popblocks:before-trellis2` (or try it in a second container made from the same image).
- **Setup** (inside the container, with the Python that FLUX / TRELLIS v1 use): `bash python/blockstage/models/setup_trellis2.sh`. It clones TRELLIS.2 at a fixed commit and compiles CuMesh, FlexGEMM, o-voxel and nvdiffrast for this GPU. It needs `nvcc` 12.8 or newer for RTX 50xx, with the same major version as torch's CUDA, and it keeps torch, torchvision, transformers, diffusers, numpy and pillow at their installed versions. TRELLIS.2's own `setup.sh` is not used: it can install torch 2.6 + CUDA 12.4 (no RTX 50xx support) and changes transformers and pillow.
- **Hugging Face access:** TRELLIS.2 encodes the picture with DINOv3 (`facebook/dinov3-vitl16-pretrain-lvd1689m`), which is gated: accept its licence on huggingface.co with your account, then `export HF_TOKEN=...` before starting genserver. Background removal uses RMBG-2.0 (`briaai/RMBG-2.0`) as TRELLIS.2 asks; if it cannot be loaded, the script uses rembg u2net (the one TRELLIS v1 uses) and says so in the job log.
- **Start:** `python3 genserver.py --gpu 0 --host 0.0.0.0 --no-fbx --trellis-script ../blockstage/models/run_trellis2.py`. The `photoreal` / `layout` mode lines at startup end with `run_trellis2.py`.
- **Settings:** environment variables set before starting genserver (each run inherits them). `TRELLIS2_PIPELINE`: `512` (fastest), `1024`, `1024_cascade` (default, the model's own), `1536_cascade` (slowest). `TRELLIS2_DECIMATE` (default 200000) and `TRELLIS2_TEXTURE` (default 2048) for the exported mesh. `TRELLIS2_ATTN`: `auto` uses flash-attn when it is installed and runs on this GPU, else PyTorch SDPA (no flash-attn build needed). `TRELLIS2_LOW_VRAM=1` keeps models on the CPU between steps; after an out-of-memory error the script retries that object once in this mode by itself. `TRELLIS2_MAX_TOKENS` (default 49152, `0` = no limit): token limit of the 1024 shape stage; a more detailed object starts one or more resolution steps lighter (896, 768, 640) instead of running out of memory (see the GPU memory note below). The full list is at the top of `run_trellis2.py`. Weights in your own folder: download each repo with `hf download <repo> --local-dir <folder>/<repo name without owner>` (for example `~/datasets/TRELLIS2/TRELLIS.2-4B`, `~/datasets/TRELLIS2/dinov3-vitl16-pretrain-lvd1689m`) and start genserver with `TRELLIS2_WEIGHTS=<folder>`; `run_trellis2.py` then loads TRELLIS.2-4B, the TRELLIS-image-large decoder, DINOv3 and RMBG-2.0 from there (the log lists each one), and anything missing from the Hugging Face cache. FLUX and TRELLIS v1 are not affected.
- **Cache:** TRELLIS.2 objects get their own cache keys (script name + `TRELLIS2_*` settings), so switching never returns a stored TRELLIS v1 object. Switching back to v1 uses the old v1 cache again.
- **Speed:** official numbers on an H100 for the 3D part: about 3 s at 512³, 17 s at 1024³, 60 s at 1536³; mesh clean-up and texture baking come on top. Not measured on the RTX 5090. The server prints the same `timing: TRELLIS` notes as for v1.
- **GPU memory (RTX 5090, 32 GB):** low-VRAM mode is on by default below 40 GB. GPU memory and time grow with an object's token count (the occupied cells of the 1024 shape stage), and detailed objects such as racks of clothes have far more tokens than simple ones. The script counts the tokens before the 1024 SLat sampling starts; an object over the limit (`TRELLIS2_MAX_TOKENS`, default 49152, TRELLIS.2's own value) starts one or more resolution steps lighter (896, 768, 640) instead of running out of memory part way and starting again (log: `shape: N tokens at resolution R`, note `detailed shape ... made at resolution R`). If an object still runs out of memory, it is made again one step lighter, and 90% of its token count becomes the limit on this GPU for the following objects and later runs too, so they start lighter instead of failing first. That learned limit is kept in `trellis2_memory.json` in genserver's cache folder (`out/trellis2/files/`, not in git; the log shows `token limit ... learned from ...`); delete the file to forget it. The `512` pipeline is the last resort (note `made with the 512 pipeline instead`). CuMesh (hole filling, simplification and remeshing) allocates GPU memory itself, outside PyTorch's cache, so the script gives PyTorch's cached memory back before every CuMesh step, including the hole filling TRELLIS.2 runs right after decoding. A failed CuMesh allocation also used to make the next object fail (`AcceleratorError: CUDA error: out of memory`); the script now clears that error, and objects that fail with a GPU error get a second try in a new process (`trying again in a new process`).
- **Output:** `.glb` with PBR textures (base colour, metallic / roughness) as PNG (TRELLIS.2's example writes WebP, which glTFast may not read), Y up like TRELLIS v1. Which way objects face is not verified. TRELLIS.2 has no text-to-3D; genserver only sends pictures.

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
- `kind` is `fbx` (save `urls.fbx` into the project and import it, Editor only), `shape` (build from `urls.json`) or `glb` (load `urls.glb`). The `POST /jobs` answer and the job carry `run`, the run folder name. A job is `done` even if some objects failed. Check each object.
- Other endpoints: `GET /health` lists which modes work, `GET /jobs` lists recent jobs, `GET /files/<name>` returns a file.
- `POST /cancel` with `{"request_id": "<message id>"}` (or `POST /jobs/<job id>/cancel`) stops the jobs of that message and its follow-ups (`<message id>-1` ...): a queued job never starts; a running one has its FLUX / TRELLIS process ended, keeps the objects already made, and the rest become `cancelled` (job status `cancelled`). A message cancelled before its request arrives is not started. `/health` has `"cancel": true` on servers that support it.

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
| `GenerationClient.cs` | Talks to the server, keeps one hidden template per block type, calls `spawner.SetGeneratedPrefab`. Prompts queue up and run one after the other. Public API: `Generate(prompt)` / `Enqueue(prompt)`, `RemoveFromQueue(entry)`, `SavedScenes()`, `LoadSavedScene(scene)`, `GenerateTypes(ids)`, `ClearGenerated()`, `GetTemplate(id)`. Events: `Started`, `ObjectReady(id, template)`, `Finished(jobId)`, `Failed(message)`. State: `Status`, `Title`, `FloorColor`, `WallColor`, `Objects`, `Queue`, `CurrentEntry`, `ShownEntry`, `CurrentEngine` |
| `GeneratedLook.cs` | Applied to every mesh object (.glb / .fbx) when it arrives: metallic 0 when the material has no metallic texture (TRELLIS v1 writes none and glTF's default is 1, so objects rendered as dark metal), base colour raised for dark textures (up to x2), and emission off (any emission in the file is cleared, so objects show plain colours). Optional `Glow From Texture` (off by default): bright, saturated pixels that stand out from their surroundings become an emission map (Bloom makes them glow), with `Glow Lights` a small point light in that colour; it also lit up parts that should not glow (a chair), hence off. Settings: GenerationClient > `Look` |
| `GenShapeBuilder.cs` | Shape program JSON → one Mesh with one submesh per colour/material. `ShapeMaterials` clones the Inspector materials (matte, metal, glass, emit) or creates URP Lit ones |
| `GlbObjectLoader.cs` | `.glb` → GameObject with glTFast, found by reflection (the project compiles without it); `WrapAndFit` |
| `PopJson.cs` | Small JSON reader/writer (shape programs have optional fields that JsonUtility cannot read) |
| `GenerationDebugPanel.cs` | On-screen prompt box, mode buttons and per-object status (Editor / desktop) |

`BlockBoardSpawner.cs` gained `SetGeneratedPrefab(id, template)`, `ClearGeneratedPrefabs()` and `RespawnType(id)`. Generated objects win over the `prefabs` list.

Testing without the board: in the FPS scene, **T** shows a virtual board at the bottom left (`VirtualBoardPanel`, added by `BoardStatusHud`). Click an empty cell to put the selected block type (buttons or keys 1-9), click a block to lift it and then an empty cell to put it down (its object floats and moves as with the real board), right-click to take a block off. Edits go through `BlockBoardReceiver.SetBlockLocal`, so they behave exactly like board events; a connected board's next state message replaces them.

Visitors: `CrowdSimulation` (added by `BoardStatusHud`) builds a NavMesh of the board grid (C1..C4 x R1..R6 only, not the aisles around it; `Limit To Grid`, `Grid Margin`) when Play starts (room floor and walls from `PopBlocksRoom`, with the runtime builder of UnityEngine.AI; no AI Navigation package needed) and walks 7 simple figures around the store. Every object on the board carves its box out of the NavMesh (carving `NavMeshObstacle`), so objects that arrive, move or go change the walkable floor by themselves. Visitors appear on the free floor just outside **R1C1** (the entrance aisle in front of it), one at a time (1.5 to 3 s apart), walk straight in onto the grid, make 3 to 6 stops (in front of an object, looking at it for a few seconds, or at a free spot), then walk to **R6C4**, step out into the aisle beside it and disappear there; after a few seconds away they come in again with new colours. Outside the grid there is no NavMesh: those steps are a straight walk (`Door Step`, at most 0.8 m) with the agent off. With an object on a door cell, the nearest free part of its edge is the door. They step around each other and the player, and wait while the player stands in the doorway. **-** / **+** (also the numpad keys) change how many there are (0 to 30): more come in one by one, the extra ones walk out at the exit. **P** turns them off (everyone gone at once) and on (they come in one by one again); in debug mode (**L**) the walkable NavMesh shows in green. Settings (count, speeds, agent radius 0.25 m for the 0.8 m aisles) are on the component.

Scene blocks: when a prompt is sent, `GenerationClient` calls `spawner.RegisterBoard()`. The blocks on the board at that moment are the scene's blocks. After that, a block put down that was not there (a new type, or one more of a type than there was) shows nothing and is not generated; it is logged and listed in the debug status panel. Lifting a scene block keeps its object: it rises `Float Height` (0.25 m), bobs, and its colliders are off. Putting a block of that type down (any cell) moves the object there in a straight line (at most `Max Move Seconds`), lowers it onto the floor and turns its colliders back on (`ObjectSettled` event). The turn stays with the object. The next prompt registers the board again; `ClearGenerated()` calls `ClearRegistration()` (every block shows again). `Only Registered Blocks` off = later blocks show and are generated as before.

Saved runs (no server): in the Editor every object the server sends is kept in `Assets/Generated/Runs/<run>/<message id>_<block>.glb`, and since this version also `<message id>_<block>_info.json` (label, prompt, real height). To show a run again, in Play mode right-click Generation Client > **Load saved run...** and pick the folder (or call `LoadSavedRun(folder)`): one object per block type, from the newest message in the folder, and the blocks on the board become the scene's blocks as with a prompt. **mock** mode does the same with `Mock Run Folder` (default `Assets/Generated/Runs/minimalist-white-coffee-bean-and-equipme__8blocks-7ead5a`) instead of asking the server; empty = the server's mock objects. Block types without a file in the folder keep their placeholder. Runs saved before the `_info.json` files have no heights: those objects are `Saved Default Height` (1 m) tall, capped by the cell; copying the server's `out/runs/<run>/<message id>_objects.json` (object-list runs) into the folder gives them their planned heights.

Prompt queue: a prompt sent while another is generating waits; prompts run one after the other. Each keeps the `Server Url` and mode set when it was queued, so a TRELLIS server and a TRELLIS.2 server can take turns: the **TRELLIS / TRELLIS.2** buttons in the open prompt bar switch `Server Url` between `Trellis Server Url` and `Trellis 2 Server Url` (GenerationClient; default `http://127.0.0.1:64123` and `:64122`, the two SSH tunnel ports) for the next prompts, and the note next to them says whether that server answers and which engine it runs (`/health`), in red when the port runs the other engine or does not answer. Any other address: the server field in debug mode (L). `PromptQueuePanel` (bottom right, added by `PromptBar`) lists them with their state (Waiting, Generating, Done, Failed, Cancelled, Stopped) and engine label (TRELLIS or TRELLIS.2, from the server's `engine` field in `/health`, `POST /jobs` and the job JSON). The queue is empty when the game starts and lists only prompts sent in this session, at most 3 rows. At most `Max Queue` (3) prompts wait or generate at once: then the panel and the prompt bar say the queue is full, and Enter does not send (nothing goes to the server; the text stays in the field) until one ends or is cancelled. x cancels a prompt: a waiting one leaves the queue (it was never sent); the generating one stops at once, the server is told to stop its job (`POST /cancel`), the objects already shown stay, and the next prompt starts. Click a Done prompt to show that scene again; **retry** on a prompt with missing objects sends it again. Background generation (every mode and server): a saved scene or a Done prompt can be shown while a prompt is generating. That prompt then goes on out of sight (row state **Background**, and `out of sight: ...` in the prompt bar): its objects are made and saved but the board keeps the chosen scene, its room colours too; the prompts queued after it also run out of sight until the queue is empty, and the next prompt sent after that is shown live again. Click the Background row to watch it live; click it once Done to show it (the last 3 finished out of sight stay in memory and show at once, older ones load from the project). The row of the scene on the board is highlighted. Clear objects stops the running prompt (its server job too) and drops the waiting ones. The prompt bar shows three lines in normal mode (`Input: <prompt>`, `Generating 2 / 8 ready`, `Enter or click to type a prompt`) and the details (mode, message id, current object, server message) in debug mode (L). **U** hides all on-screen UI (prompt bar, queue, virtual board, debug panels) and shows it again (`ScreenUi.Hidden`); Enter for a prompt also brings it back. Keys keep working while it is hidden; the 3D scene, including debug mode's floor grid and NavMesh overlay, stays.

Saved scenes: each finished prompt writes `Assets/Generated/Runs/<run>/<message id>_scene.json` (prompt text, engine, title, floor / wall colours, the object files). **Saved scenes** in the queue panel lists them by prompt text with the engine and time, newest first; click one to show it again (no server). Showing a saved scene is not a queue entry; a prompt that is generating goes on out of sight (see the background generation above).

Each new scene (a prompt or a saved scene) starts empty: the previous scene's objects go, and a block whose type has no object in the new scene (not in it, failed or cancelled) is a plain white cube (`BlockBoardSpawner` > `Scene Block Color`). Clear objects goes back to the coloured cubes. Messages saved before the scene files are listed too: the prompt text comes from the run folder name and the engine is guessed from the GLB (TRELLIS.2 writes a metallic / roughness texture, TRELLIS v1 does not).

Lighting: `FpsRendering` makes the scene's lights `Light Scale` (1.6) times and the ambient light `Ambient Scale` (1.3) times brighter while the FPS scene plays; the scene asset keeps its own values. In debug mode (L) the I key switches between the two to compare.

GenerationClient Inspector notes:

- `Roles`: the meaning of each block id. With the default object list (`--plan list`) the server does not use them (only the mock modes do); with `--plan roles` they are the hints for the plan.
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
| GLB objects fail with "install glTFast" | Install `com.unity.cloud.gltfast` (only needed when the server sends `.glb`: `--no-fbx` or no Blender) |
| "only the Unity Editor can import" an `.fbx` | Built player: start genserver with `--no-fbx` |
| Objects show plain colours, no texture | The server converted with assimp. Start it with `--no-fbx` (or use Blender) |
| `TRELLIS: NotImplementedError: No operator found for memory_efficient_attention_forward ... (torch.float32) ... capability (12, 0) (too new)` | The Python has xformers (for example a Docker image), and DINOv2 (TRELLIS' image encoder) uses it in float32, which xformers cannot do on RTX 50xx. `run_trellis.py` now sets `XFORMERS_DISABLED=1` and turns xformers off in DINOv2 after loading. Pull and restart genserver |
| `RuntimeError: No CUDA GPUs are available` (or startup line `torch sees no CUDA GPU`) | The process cannot see a GPU: wrong `--gpu` number, or the container lost its GPU (then `nvidia-smi` in the container fails too; restart the container from the host). |
| The first GPU request takes 20 minutes or more | The model weights are downloaded once: FLUX.2 klein (about 17 minutes at 14 MB/s on the lab server on Dec 9), DINOv2 1.1 GB, rembg 176 MB, TRELLIS. They stay in `~/.cache` of the container user. Setting `HF_TOKEN` gives faster Hugging Face downloads |
| A request takes minutes | Expected for photoreal / layout: see "Where the time goes" below. The server prints `timing:` notes per step and Unity shows `finished in N s` |
| Server prints `FBX: off (no Blender found ...)` | Install bpy (section 4b) and pass `--blender` |
| No `out/runs/` folder on the server | The server runs old code: pull, then stop and restart `genserver.py`. The startup lines print the full path of the runs folder |
| GLB works in the Editor, empty in a Quest build | IL2CPP stripping. Add `Assets/link.xml`: `<linker><assembly fullname="glTFast" preserve="all"/></linker>` |
| Same objects every time | Cache: same prompt + type + size gives the stored result. Send `no_cache: true` or delete `python/genserver/out/` |
| TRELLIS.2: `pipeline load failed: ... gated repo ... dinov3` | Accept the DINOv3 licence on huggingface.co (section 4c) and start genserver with `HF_TOKEN` set |
| Objects stay cubes, log: `TRELLIS: ... out of memory` | See the GPU memory note in section 4c (fixed in `run_trellis2.py`; pull and restart genserver). Objects still missing: press **retry** on the prompt in the queue panel (or send the same prompt again) without changing the board: the server takes the finished objects from its cache and makes only the missing ones from the object pictures it already cut out (no new FLUX photo) |
| `setup_trellis2.sh`: `error: no nvcc` or `needs nvcc 12.8 or newer` | Install the CUDA toolkit with the same version as torch's CUDA (12.8 for the current setup) in the container, or use a CUDA `-devel` image |
| Logs | Server console. FLUX/TRELLIS output goes to `python/genserver/out/logs/<job>.log` |

### Where the time goes (GPU modes)

Measured in the blockstage benchmark (RTX 5090, models already on disk): FLUX.2 klein loads in about 4 s and draws an image in about 1 s (2 s for a 1280x768 scene); TRELLIS loads in about 20 s and needs 14 to 38 s per object (4 to 6 s for the 3D, 10 to 23 s for the mesh simplification and texture baking). So 8 block types take about 2 to 5 minutes of TRELLIS alone. On top of that, each step starts a new Python process (imports, model load), photoreal mode runs FLUX two or three times and asks Claude up to three times (when a key is set), and the very first request on a new machine or container downloads the model weights. Objects are sent to Unity one by one as soon as each is ready (unless FBX conversion is on, which waits for all of them). The server's `timing:` notes show the real numbers per step.

## 10. Tested and not tested

- Tested:
  - The server in all four modes. Claude mode ran against a fake Messages API: thinking blocks, a 529 retry, the blockstage fix loop and a broken answer. photoreal ran with fake FLUX/TRELLIS scripts and the fake API: concept photo, art direction with the photo attached, photo check with a redraw, template prompts without Claude, and `generate_to_unity.py` writing a set.
  - The cache and follow-up jobs with `style_of`.
  - The Unity scripts against stub Unity classes (C# 7.2): the mesh builder matches the Python mesher on 22 objects, triangle winding was checked by signed volume, and fitting math was checked. `GenerationClient` ran a full prompt → job → objects → spawner → new-type follow-up flow against the real server.
  - Exported `.glb` files load in trimesh.
  - Run folders and FBX delivery with fake FLUX/TRELLIS and real Blender (bpy 4.2.0 and 4.5.17): `.fbx` with embedded texture linked to the material (read back in Blender), cached objects not converted twice, fallback to `.glb` without Blender and when a conversion fails. assimp 5.3.1: texture link lost (see 4b).
  - `run_trellis2.py` with a fake TRELLIS.2 package: job flow, JSON lines, text jobs refused, out-of-memory retry, RMBG-2.0 to u2net fallback, error hints. Its SDPA stand-in for flash-attn against TRELLIS.2's real sparse attention code on CPU (equal and unequal sequence lengths, self, cross and windowed attention). The checks in `setup_trellis2.sh` with fake nvcc versions.
- **Not tested yet:**
  - TRELLIS.2 on a GPU, the extension builds in `setup_trellis2.sh`, and the quality and speed of TRELLIS.2 objects compared with TRELLIS v1.
  - The real Claude API (no key here) and real FLUX/TRELLIS (no GPU here).
  - The scripts inside the Unity Editor, glTFast loading (written against glTFast 6.x docs, through reflection), and URP material setup from code.
  - Unity's OBJ/MTL import, and which way TRELLIS meshes face.
  - Saving and importing `.glb` (glTFast Editor import) and `.fbx` files during Play (AssetDatabase calls checked only against stubs), their materials in URP, and whether FBX models face the same way as the `.glb` version (expected, from the axis settings).
