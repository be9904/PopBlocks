# Block board message format and coordinates (protocol v1)

For the Unity side. It describes what the ESP32 board sends over Wi-Fi, in which format, and how board cells map to positions in the Unity virtual space. A Korean copy is in `PROTOCOL.ko.md`.

> The quickest path is `BlockBoardReceiver.cs` + `BlockBoardSpawner.cs` (in `Assets/Scripts/BlockBoard/`). The receiver does all the networking (subscribe, duplicates, lost packets) and gives you three events. The spawner turns cells into world positions and back. Sections 5 and 6 only matter if you write your own receiver.

## 1. Overview

```
ESP32 (board)  ──UDP 5005, JSON──▶  PC (Unity)
               ◀──UDP 5006, subscribe──
```

| Item | Value |
|---|---|
| Transport | UDP, inside one Wi-Fi network |
| ESP32 → PC | port **5005**. One packet = one JSON message (UTF-8, no newline, at most about 400 bytes) |
| PC → ESP32 | port **5006**. `{"type":"subscribe","port":5005}` **every 2 seconds** |
| No subscriber | the ESP32 broadcasts to the whole local network |
| Subscription lifetime | the ESP32 stops sending to a PC after 10 s without a subscribe |
| Full state | a `state` message every second and right after any change |
| Latency | about 0.15 s from placing a block (40 ms scan × 3 confirmations + Wi-Fi) |

## 2. Coordinates

```
              (away from the user, +Z)
        ┌────┬────┬────┬────┐
   R6   │    │    │    │    │   row 5
        ├────┼────┼────┼────┤
   R5   │    │    │    │    │   row 4
        ├────┼────┼────┼────┤
   R4   │    │    │    │    │   row 3
        ├────┼────┼────┼────┤
   R3   │    │    │    │    │   row 2
        ├────┼────┼────┼────┤
   R2   │    │    │    │    │   row 1
        ├────┼────┼────┼────┤
   R1   │    │    │    │    │   row 0   ← user side (front)
        └────┴────┴────┴────┘
        ●  C1   C2   C3   C4   → +X
     origin col 0 … col 3
```

### Board → message

- `row`: 0 to 5 = R1 to R6 as printed on the board. **row 0 (R1) is the row nearest the user.**
- `col`: 0 to 3 = C1 to C4 as printed. **col 0 (C1) is on the left** (seen from the user).
- `cell`: the printed label `"R{row+1}C{col+1}"` (row 0, col 2 → `"R1C3"`).
- `state.cells[i]`: `i = row × cols + col` (cols = 4).

### Board → Unity (as used by BlockBoardSpawner)

| Board | Unity |
|---|---|
| Board surface | XZ plane, Y up |
| Origin | front-left outer corner of cell R1C1, represented by the `boardOrigin` transform |
| C1 → C4 (`col` 0 → 3) | +X |
| R1 → R6 (`row` 0 → 5) | +Z (away from the user) |
| Center of cell (row, col) | `((col + 0.5) × cellSize, 0, (row + 0.5) × cellSize)` in `boardOrigin` space |
| Whole board | `4 × cellSize` along X, `6 × cellSize` along Z |

```csharp
// cell → world
Vector3 local = new Vector3((col + 0.5f) * cellSize, 0f, (row + 0.5f) * cellSize);
Vector3 world = boardOrigin.TransformPoint(local);

// world → cell (clicks, raycasts, snapping)
Vector3 p = boardOrigin.InverseTransformPoint(world);
int col = Mathf.FloorToInt(p.x / cellSize);
int row = Mathf.FloorToInt(p.z / cellSize);
bool inside = row >= 0 && row < 6 && col >= 0 && col < 4;
```

- Because everything goes through `boardOrigin`, moving, rotating or scaling that transform moves the whole virtual board. For AR later, place `boardOrigin` on the tracked board's front-left corner.
- `cellSize`: any value works for a purely virtual scene (1 = one Unity unit per cell). To match the physical board, use the real cell pitch in meters. **It has not been measured yet**; ask Junghoon.
- Blocks report only their type (`id`) and cell. Block rotation is not sensed.

## 3. Messages (ESP32 → PC)

Every message has `type`, `seq` (send order, starts at 0, +1 per message) and `ms` (milliseconds since the ESP32 started). All fields are flat, so Unity's `JsonUtility` reads them directly.

| type | When | Fields |
|---|---|---|
| `hello` | the ESP32 joined Wi-Fi, or a new PC subscribed | `proto`, `board`, `rows`, `cols` |
| `place` | a block was placed on a cell | `row`, `col`, `cell`, `id`, `mv` |
| `remove` | a block was lifted | `row`, `col`, `cell`, `id` (the lifted block) |
| `unknown` | a block with an unlisted voltage was placed | `row`, `col`, `cell`, `mv` |
| `state` | every second and right after any change | `board`, `rows`, `cols`, `cells` (24 entries) |
| `prompt` | **not from the board**: from the UI / AI side, or a scenario file | `text`, `source` |

### Examples

```json
{"type":"hello","proto":1,"board":"board1","rows":6,"cols":4,"seq":0,"ms":2310}
{"type":"place","row":0,"col":2,"cell":"R1C3","id":"R10k","mv":1389,"seq":7,"ms":5120}
{"type":"remove","row":0,"col":2,"cell":"R1C3","id":"R10k","seq":9,"ms":7300}
{"type":"unknown","row":1,"col":1,"cell":"R2C2","mv":1700,"seq":11,"ms":8000}
{"type":"state","board":"board1","rows":6,"cols":4,"cells":["","","R10k","","","?","","","","","","","","","","","","","","","","","",""],"seq":12,"ms":9000}
```

### Fields

| Field | Type | Meaning |
|---|---|---|
| `type` | string | one of the five types above |
| `proto` | int | protocol version, currently 1 |
| `board` | string | board name (firmware `BOARD_ID`, default `board1`), for telling several boards apart |
| `rows`, `cols` | int | 6 and 4 |
| `row`, `col` | int | zero-based, see section 2 |
| `cell` | string | printed label such as `"R1C3"` |
| `id` | string | block type, see section 4 |
| `mv` | int | measured voltage in mV; for debugging only, not needed for placement |
| `cells` | 24 strings | order: R1's C1 to C4, then R2's C1 to C4, …, R6. `""` = empty, `"?"` = unknown block |
| `seq` | int | send order; restarts at 0 when the ESP32 restarts |
| `ms` | int | milliseconds since the ESP32 started |

- When a block is swapped for another one without an empty moment in between, only `place` arrives (no `remove`). Treat it as "replace whatever was on that cell". BlockBoardReceiver raises `BlockRemoved` (old) and then `BlockPlaced` (new).
- Lifting an unknown block gives `remove` with `id` = `"?"`.

## 4. Block ids

The names currently in the firmware's table. The id is the resistor inside the block (`R10k` = 10 kΩ). New blocks will add new ids. In Unity, map **id → prefab**; which id means which game object is up to the team.

| id | Resistor in the block | Note |
|---|---|---|
| `R1k` | 1 kΩ | |
| `R2k2` | 2.2 kΩ | |
| `R3k3` | 3.3 kΩ (estimated) | a real block exists |
| `R4k7` | 4.7 kΩ | |
| `R10k` | 10 kΩ | a real block exists |
| `R22k` | 22 kΩ | |
| `R47k` | 47 kΩ | |
| `R100k` | 100 kΩ | |
| `?` | not in the table | in `state.cells` and `unknown` messages |

## 5. PC → ESP32 (subscribe)

| Send | Meaning |
|---|---|
| `{"type":"subscribe","port":5005}` | send to port 5005 of this PC. Repeat every 2 s. On the first one the ESP32 immediately sends `hello` and `state` |
| `{"type":"unsubscribe","port":5005}` | stop sending to this PC (when the program exits) |
| `{"type":"sync"}` | send a `state` now |

- If you do not know the ESP32's IP, send to the network's broadcast address (for example `192.168.0.255`) or `255.255.255.255`, port 5006.
- The ESP32 serves up to 4 PCs at once.

## 6. UDP caveats and receiver rules (only if you write your own receiver)

UDP packets can be lost, duplicated or reordered. BlockBoardReceiver.cs already does all of this:

1. **`state` is the source of truth.** On each `state`, compare with your grid and change only the cells that differ. A lost `place` or `remove` is fixed within 1 second.
2. **Drop duplicates and old packets with `seq`:** ignore a message whose `seq` is not greater than the last one you accepted.
3. **ESP32 restart:** reset your `seq` record on `hello`. Since `hello` can be lost too, also treat it as a restart when `ms` drops by more than 2 s, or when old-looking `seq` values arrive 3 times in a row.
4. **Disconnected:** no message for 3 seconds (a `state` arrives every second).
5. **Keep the subscription:** send subscribe every 2 seconds.

## 7. Using it in Unity

```csharp
public class MyPlacer : MonoBehaviour
{
    public BlockBoardReceiver receiver;
    public BlockBoardSpawner spawner;   // for CellToWorld / TryWorldToCell

    void OnEnable()
    {
        receiver.BlockPlaced  += OnPlaced;
        receiver.BlockRemoved += OnRemoved;
        receiver.UnknownBlock += OnUnknown;
    }

    void OnDisable()
    {
        receiver.BlockPlaced  -= OnPlaced;
        receiver.BlockRemoved -= OnRemoved;
        receiver.UnknownBlock -= OnUnknown;
    }

    void OnPlaced(BlockEvent e)
    {
        Vector3 world = spawner.CellToWorld(e.row, e.col);
        Debug.Log($"{e.id} placed on {e.cell} at {world}");
    }

    void OnRemoved(BlockEvent e) { Debug.Log($"{e.id} removed from {e.cell}"); }
    void OnUnknown(BlockEvent e) { Debug.Log($"unknown block on {e.cell} ({e.mv} mV)"); }
}
```

- Events are raised on Unity's main thread, so `Instantiate` and `Destroy` are safe inside them.
- Current state: `receiver.GetBlock(row, col)`, `receiver.GetAllBlocks()`.
- Connection: `receiver.IsConnected` and the `receiver.ConnectionChanged` event.
- When Play starts, the ESP32 sends its current `state`, so blocks already on the board arrive as `BlockPlaced` (with `mv` = -1).
- `BlockBoardSpawner.cs` spawns a prefab per id on the cell and removes it again. Use it as is or replace `OnPlaced` / `OnRemoved`. Its gizmos draw the 6 × 4 grid in the Scene view.

## 8. Working without the board

Scenario files replay realistic block input (10 placements, a prompt, then rearranging) without the board, Wi-Fi or Python: see **docs/SCENARIOS.md** (`BlockBoardReplay.cs` in Unity, or `python/tools/replay_board.py`).


```
python python/tools/fake_board.py --demo     # random place/remove every 1.5 s
python python/tools/fake_board.py            # type commands: p 1 3 R10k / r 1 3 / u 2 2 1700 / c / s / q
```

`fake_board.py` sends the same messages on the same ports as the ESP32. Run it while Unity is in Play mode. On the same PC, setting the receiver's `Esp Address` to `127.0.0.1` makes it reliable. `udp_monitor.py` prints what arrives, without Unity (close it before pressing Play; it uses the same port).

## 9. Versions

| Version | Changes |
|---|---|
| 1 | first version: hello, place, remove, unknown, state + subscribe, unsubscribe, sync |

New fields will only be added, never renamed or removed. `JsonUtility` ignores unknown fields, so older Unity code keeps working.
