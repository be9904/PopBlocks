# PopBlocks: block board + Unity

The ESP32 block board sends which block sits on which cell over Wi-Fi, and Unity places objects at the matching positions in a virtual space. This repository has everything for that link.
Message format and coordinates: **docs/PROTOCOL.md**. Korean copies: `README.ko.md`, `docs/PROTOCOL.ko.md`.

## Repository layout

```
PopBlocks/                           Unity project at the repository root
├─ Assets/Scripts/BlockBoard/        Unity scripts (receiver, spawner, area, replay)
├─ Assets/Scripts/Generation/        AI generation client: prompt → objects on the cells
├─ Assets/BlockBoardScenarios/       scenario files for testing without the board
├─ python/tools/                     fake_board.py, udp_monitor.py, replay_board.py, bridge.py
├─ python/genserver/                 AI generation server (Claude API, FLUX + TRELLIS), to_unity.py
├─ python/blockstage/                AI model benchmark code the server builds on
├─ esp32/                            firmware (Junghoon)
├─ docs/                             PROTOCOL (English + Korean), SCENARIOS, PIPELINE
└─ README.md, README.ko.md
```

## Who does what

| Part | Owner | Files |
|---|---|---|
| Board hardware, firmware, Wi-Fi setup | Junghoon | `esp32/` (comments in Korean), `python/tools/bridge.py` |
| Unity virtual space, coordinates, placement | Unity teammate | `Assets/Scripts/BlockBoard/`, `Assets/Scripts/Generation/`, `docs/PROTOCOL.md`, `docs/PIPELINE.md`, `python/tools/fake_board.py` |
| AI generation server, API key, GPU machine | Junghoon | `python/genserver/`, `python/blockstage/` |

## Files

| File | Runs on | What it does |
|---|---|---|
| `Assets/Scripts/BlockBoard/BlockBoardReceiver.cs` | Unity | UDP receive, subscribe, lost-packet recovery, cell state. Events `BlockPlaced`, `BlockRemoved`, `UnknownBlock` |
| `Assets/Scripts/BlockBoard/BlockBoardSpawner.cs` | Unity | Example: cell ↔ world position (`CellToWorld`, `TryWorldToCell`), spawns a prefab per block id |
| `Assets/Scripts/BlockBoard/BlockBoardArea.cs` | Unity | Skeleton: life-size board area on the floor (outline, grid, labels, standing zone), placed in front of the user at start; links the spawner |
| `Assets/Scripts/BlockBoard/BlockBoardReplay.cs` | Unity | Plays a scenario file into the receiver (no board, no network); receiver `Use Network` off |
| `Assets/Scripts/BlockBoard/BoardCoordinates.cs` | Unity | The single source of the cell ↔ position math (labels, indices, cell centers/bounds, point → cell, snapping); spawner and area use it |
| `Assets/Scripts/BlockBoard/Editor/BlockBoardDemoSceneBuilder.cs` | Unity Editor | Menu **PopBlocks → Open Offline Demo Scene**: desktop scene with the board area and scenario 1 on loop (no headset needed) |
| `Assets/Scripts/BlockBoard/Scene/` | Unity | Prompt scene: edit blocks with the mouse, type a prompt, Confirm, and the board becomes a 3D scene (menu **PopBlocks → Open Prompt Scene Test**, docs/PROMPT_SCENE.md) |
| `Assets/BlockBoardScenarios/*.txt` | Unity / PC | Three block-input scenarios with a prompt (docs/SCENARIOS.md), plus `test_coordinates_check.txt` (corners and row/column walks, to check the mapping) |
| `python/tools/replay_board.py` | PC | Plays a scenario file over UDP like the real board |
| `python/tools/fake_board.py` | PC | Fake board that sends the same messages, for working without the hardware |
| `python/tools/udp_monitor.py` | PC | Prints the board's messages without Unity (network check) |
| `python/tools/bridge.py` | PC | Fallback without Wi-Fi: USB cable → Unity |
| `esp32/block_scanner_wifi/block_scanner_wifi.ino` | ESP32 | Block detection + Wi-Fi (UDP) sender |
| `esp32/block_scanner_v3/block_scanner_v3.ino` | ESP32 | Earlier version without Wi-Fi (tested on the real board) |
| `Assets/Scripts/Generation/GenerationClient.cs` | Unity | Sends the prompt + board to the AI server, builds one object per block type, hands it to the spawner (`SetGeneratedPrefab`) |
| `Assets/Scripts/Generation/GenShapeBuilder.cs` | Unity | Shape program JSON (Claude output) → mesh, no package needed |
| `Assets/Scripts/Generation/GlbObjectLoader.cs` | Unity | `.glb` meshes (TRELLIS) via the glTFast package, fitted to a cell |
| `Assets/Scripts/Generation/GenerationDebugPanel.cs` | Unity | On-screen prompt box and status for testing |
| `python/genserver/genserver.py` | PC / GPU machine | AI generation server. Modes: `claude` (main), `flux_trellis`, `mock`, `mock_glb` |
| `python/genserver/to_unity.py` | PC | Generated objects → `.obj`/`.mtl` and `.glb` files for `Assets/` |
| `python/genserver/test_client.py` | PC | Sends a request like Unity does, without Unity |
| `docs/PIPELINE.md` | doc | AI pipeline: setup, HTTP protocol, coordinates, troubleshooting |
| `docs/PROTOCOL.md` | doc | Messages, coordinates, receiver rules |

## AI generation (prompt → objects)

Start the server (`cd python/genserver`, `python genserver.py --mock` for fake objects, or `python genserver.py` with `ANTHROPIC_API_KEY` set), add `GenerationClient` + `GenerationDebugPanel` to `BoardArea`, press Play, and type a prompt or let a scenario's `prompt` line trigger it. Everything else: **docs/PIPELINE.md**.

## Life-size area (MR)

Add `BlockBoardArea` and `BlockBoardSpawner` to one object (`BoardArea`), and `BlockBoardReceiver` to another. Set the XR Origin's Tracking Origin Mode to Floor. On Play the board area appears on the floor 1 m in front of the headset, at `cellWorldSize` meters per cell (default 0.6 m). Details, drawings and the scene hierarchy: the "Unity scene skeleton (life-size)" page of the shared guide.

## Unity: start without the board

1. The two scripts are in `Assets/Scripts/BlockBoard/`. They are already in this Unity project.
2. Create an empty GameObject and add both components.
3. Optional: create an empty child at the board's front-left corner and assign it to the spawner's `Board Origin`. Set `Cell Size`.
4. Press Play, then in a terminal run `python python/tools/fake_board.py --demo` (Python 3, no extra packages).
5. The Console shows `[BlockBoard] Board connected`, and colored cubes appear and disappear on the cells.
6. Add prefabs per block id (for example `R10k`) in the spawner's `Prefabs` list, or write your own placement script using the events (docs/PROTOCOL.md section 7).

If nothing arrives: set the receiver's `Esp Address` to `127.0.0.1`, and allow the Unity Editor (and Python) when Windows Firewall asks.

## With the real board

1. Junghoon sets up the ESP32 on a 2.4 GHz network (laptop or phone hotspot, a lab router, or the ESP32's own Wi-Fi "BlockBoard"). The ESP32 does not support 5 GHz. Campus Wi-Fi with a login page or account login is not recommended.
2. Connect the PC running Unity to the same network.
3. Optional check without Unity: `python python/tools/udp_monitor.py` (close it before pressing Play).
4. Press Play in Unity. If discovery by broadcast fails, enter the ESP32's IP address (shown on its serial monitor) in the receiver's `Esp Address`.
5. Without Wi-Fi: firmware `SERIAL_HUMAN 0`, USB cable, `pip install pyserial`, `python python/tools/bridge.py --port COM5`. Unity stays the same.

## Troubleshooting

| Symptom | Check |
|---|---|
| Console: "Cannot open UDP port 5005" | `udp_monitor.py` or another Unity instance is using the port |
| Nothing arrives | same network? Windows Firewall allows Unity Editor / Python? On a network Windows marks as "Public", allow public too, or switch it to "Private" |
| Works with `udp_monitor.py --esp <ip>` but not without | the network blocks broadcast; put the IP in `Esp Address` |
| Blocks show up as `?` | a block whose voltage is not in the firmware table yet; Junghoon adds it |

## Tested and not tested

- Tested on a PC: firmware logic (Wi-Fi part simulated with real UDP sockets) → `udp_monitor.py`, firmware → Unity receiver, `fake_board.py` → Unity receiver. Lost, duplicated and late packets and an ESP32 restart were tested against the receiver, and `TryWorldToCell` was checked.
- **Not tested yet:** the Wi-Fi firmware on the real ESP32, the scripts inside the Unity Editor (compiled only against stub Unity classes, C# 7.2), and the campus network.
- The real cell size of the printed board has not been measured yet.
- AI pipeline: tested with mock modes, a fake Claude API and fake FLUX/TRELLIS scripts; not yet with the real Claude API, a real GPU, or inside the Unity Editor (details in docs/PIPELINE.md).
