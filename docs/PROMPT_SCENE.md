# Prompt scene: board + prompt → pop-up interior

A desktop test scene in Unity. You move blocks on the board (with the mouse, a scenario file, or the real board),
type a prompt such as "cozy warm book popup", press **Confirm**, and the blocks turn into the furniture of a pop-up
store interior, like `python/blockstage`.

Open it with the menu **PopBlocks → Open Prompt Scene Test**, then press Play.

## The room

As in blockstage's venue: the board is the **room floor**. The entrance and the viewer are on the **R1** side, the walls
are **behind R6** (back wall) and **along C1** (left wall), and the C4 side is open. One cell is a 0.8 × 0.8 m block
(blockstage's unit block); pieces can be up to 2.4 m tall. The floor and walls take the scene's colours.

## What happens

| You do | The scene does |
|---|---|
| Place blocks | Each block shows as a **plain block** (a cube in the block's colour). |
| Confirm a **new prompt** | The whole room is designed at once: every block gets its own piece of furniture, designed with its neighbours and the walls. When generation finishes, the plain blocks turn into those pieces. |
| Confirm the **same prompt** | The room is kept: pieces stay as they are and follow their blocks. Blocks that are still plain (added since) are designed to fit the existing room. |
| **Regenerate** | Designs the whole room again for the same prompt. |
| Click a piece, type its own prompt, **Regenerate this piece** | Only that piece is redone from its prompt (like `gen.py block`), reusing the room's colours. |
| Move a block | Its piece moves with it and keeps its look. Recorded as `move R1C1 -> R3C2`. |
| Lift a block | The piece lifts and hovers. If a block with the same id is put down within 4 s, the piece moves there; otherwise it is removed. |

**Neighbours and walls.**
- Pieces against a wall back onto it and face into the room (shelving, photo backdrops); the entrance side stays open.
- Neighbours of the same kind join into one piece: counters into a long counter, shelves into a shelving wall, seats into
  a sofa, tables into a long display table, plants into a planter row (joined pieces meet at the shared cell edge).
- Seating faces the table, counter or photo spot next to it; a lamp stands at the edge next to what it lights;
  display figures face visitors.

**Block roles** (Inspector, on the `PromptScene` object): what each block id stands for. Defaults:

| R1k | R2k2 | R3k3 | R4k7 | R10k | R22k | R47k | R100k |
|---|---|---|---|---|---|---|---|
| counter | plant | lamp | shelf | display figure | display table | seating | photo spot |

Both generators use them (Claude gets them as role hints). These replace the outdoor placeholders in docs/SCENARIOS.md
(house, tree, …) for this scene; the team can change them any time.

- **Live follow** (on by default): pieces follow the blocks right away. Off: the scene waits for Confirm.
- **History**: every place / move / remove / generation, with the step number (= confirms so far) and time. **Copy history** copies it.
  After each Confirm the session is saved as JSON under Unity's `persistentDataPath/BoardSessions` (the path is shown in the panel).
- Prompts in scenario files (`"type":"prompt"`) are confirmed automatically. To feed a scenario, enable **Block Board Replay** on the `BlockBoard` object.

## Mouse

| Action | Effect |
|---|---|
| Left-click an empty cell | Place the selected block |
| Click a block (no drag) | Select its piece (yellow outline) to give it its own prompt |
| Drag a block | Move it. Drop it off the board to remove it |
| Right-click a block | Remove it |
| Keys 1–8 or the bar at the bottom | Choose the block id (9 = unknown block `?`) |

Mouse edits go through `BlockBoardReceiver.SetBlockLocal`, so they raise the same events as the real board.
With the real board connected, its next `state` message overrides mouse edits.

## Generators

| Generator | Needs | Result |
|---|---|---|
| **Offline** (default) | nothing | Instant. A theme from words in the prompt (cozy, spooky, seaside, winter, neon, garden; other prompts get a colour scheme) and hand-written furniture with the room rules above. For testing the flow. |
| **Claude CLI** | Claude Code logged in once. Uses `claude` on PATH, or else the newest copy bundled with the Claude desktop app (`%LOCALAPPDATA%\Claude-Data\…\claude-code\…\claude.exe`; run it once and type `/login`). No API key. | Claude designs the room from the prompt, the roles, the walls and every cell's neighbours. About 2 minutes for 10 blocks, about 30 s for one piece. Cached in `<project>/BoardConcepts/` per prompt + board + roles. |

The Claude generator follows `python/blockstage/gen.py`:
- the same brief ("You design temporary interiors (pop-up stores, exhibition booths) …") and rules text
  (realistic heights, 6–25 parts, nothing floating, one palette);
- every answer is checked with `ShapeValidator` (a port of `shapes.validate`: parts must stay inside the cell and
  below 2.4 m, 0.06 m tolerance). Pieces that break it are sent back with the problem list, up to 2 rounds, like
  `validated()` / `fix_block()` (the pieces of one round are asked in parallel);
- one piece can be regenerated from its own prompt, like `gen_block()`.

If the Claude CLI fails (not logged in, timeout), the panel shows the error and the scene stays as it was.
Cells Claude leaves out get the offline piece for that cell. The last request and answer are saved as
`claude_last_request.txt` / `claude_last_answer.txt` in Unity's `temporaryCachePath`, for debugging.

## Format

Shape programs as in `python/blockstage/SHAPE_SPEC.md`, one piece per cell:

```json
{"title": "Cozy Book Nook", "prompt": "cozy warm book popup", "layout": "R6:  R100k  .  .  . ...",
 "env": {"floor": "#9b7653", "wall": "#efe3c8", "sky": "#f3d7a7", "light": "#ffe2b0"},
 "block": {"w": 0.8, "d": 0.8, "h": 2.4},
 "cells": {
   "R3C2": {"id": "R1k", "label": "Checkout counter", "yaw": 0, "parts": [{"t": "box", "p": [0,0.02,0.47], "s": [0.72,0.5,0.94], "c": "#e8d3a9"}]},
   "R4C4": {"id": "R2k2", "copy": "R3C1", "yaw": 90}
 }}
```

- Cell frame: origin at the cell centre on the floor, x toward C4, y toward the back wall (R6), z up, metres.
  Unity shows spec (x, y, z) at (x, z, y), scaled so a 0.8 m cell fits the board's cell size.
- `yaw`: degrees counter-clockwise seen from above; 0 = the piece's front faces R1 (the entrance), 90 = faces the C4 side,
  so a piece against the back wall has yaw 0 and one against the left wall yaw 90.
- `copy`: reuse another cell's parts (saves output).

## Files

| File | What it does |
|---|---|
| `Scene/BoardSceneDirector.cs` | Panel, Confirm logic, room shell, plain blocks → pieces, pieces follow their blocks, roles, history, session file, cache |
| `Scene/BlockBoardMouseEditor.cs` | Mouse editing, selecting a piece, labels over the cells, block bar |
| `Scene/ShapeValidator.cs` | Port of `shapes.validate`: do all parts stay inside the cell? |
| `Scene/ShapeProgramBuilder.cs` | Shape program → Unity meshes and materials (box, cylinder/cone, sphere, torus; rep; rot) |
| `Scene/OfflineConceptGenerator.cs` | Offline furniture with the room rules |
| `Scene/ClaudeCliConceptGenerator.cs` | Runs `claude -p` (gen.py-style brief, walls, roles, neighbours), validates and fixes, single-piece requests |
| `Scene/BoardConcept.cs`, `Scene/MiniJson.cs` | Scene data, block roles and kinds, and a small JSON reader/writer |

## Tested and not tested

- Compiled against Unity 6000.6 (with the Input System). A standalone test generated offline rooms for six prompts on the
  scenario-1 board (every piece inside its 0.8 m cell and below 2.4 m), and checked the room rules: counters side by side
  become one long counter meeting at the shared edge, shelves on the back wall join and face the room, a shelf on the left
  wall faces right, an armchair faces the table next to it; roles map to furniture kinds; the Claude request carries the
  interior brief, the walls and the neighbours. `ShapeValidator` was checked against hand-made cases.
- Real Claude runs on the scenario-1 board, "cozy warm book popup": 117 s, 10 pieces all inside their cells (display
  tables, checkout counter, bookcase, reading lamp, planters, armchair, book-arch photo spot); one piece regenerated from
  its own prompt in 30 s. An earlier run showed the fix loop correcting a piece that left its cell (17 s).
- **Not tested yet:** the scene in Play mode (rendering, the room, plain block → piece, selecting a piece, the panel).
